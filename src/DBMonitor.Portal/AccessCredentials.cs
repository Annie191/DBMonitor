using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using static DBMonitor.Portal.AlertStore;

namespace DBMonitor.Portal;

public sealed partial class AccessStore
{
    static byte[] Derive(string password,string salt,int iterations)=>Rfc2898DeriveBytes.Pbkdf2(password,Convert.FromBase64String(salt),iterations,HashAlgorithmName.SHA256,32);
    static bool PasswordMatches(Dictionary<string,object?> row,string password)=>row["hash"] is string hash&&row["salt"] is string salt&&CryptographicOperations.FixedTimeEquals(Derive(password,salt,(int)Number(row,"iterations")),Convert.FromBase64String(hash));
    static void ValidatePassword(string password){if(password is null||password.Length is <12 or >128)throw new ArgumentException("密码须为 12–128 个字符，不会自动去除空格。");}
    static void SetPassword(SqliteConnection db,SqliteTransaction tx,string id,string password)
    {
        var salt=Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));var hash=Convert.ToBase64String(Derive(password,salt,Iterations));
        Run(db,tx,"UPDATE users SET hash=$hash,salt=$salt,iterations=$iterations,version=version+1,failures=0,locked_until=NULL WHERE id=$id",("$id",id),("$salt",salt),("$hash",hash),("$iterations",Iterations));
        Run(db,tx,"DELETE FROM activation_tokens WHERE user_id=$id",("$id",id));Revoke(db,tx,id);
    }
    public (AccessUser User,string Session)? Login(string? username,string? password,string? code,string ip,string agent)
    {
        if(username?.Length>64||password is null||password.Length>256||code?.Length>128)return null;
        using var db=Open();using var tx=db.BeginTransaction();
        var row=Read(db,tx,"SELECT * FROM users WHERE username=$name",("$name",LoginName(username??""))).FirstOrDefault();
        var passwordValid=row is not null&&PasswordMatches(row,password);
        if(row is null||row["hash"] is null)_=Derive(password,Convert.ToBase64String(new byte[24]),Iterations);
        var valid=passwordValid&&row is not null&&Text(row,"status")=="active"&&(!DateTimeOffset.TryParse(Text(row,"locked_until"),out var until)||until<=DateTimeOffset.UtcNow);
        if(valid&&row!["mfa"] is string)valid=VerifyMfa(db,tx,row,code??"");
        if(!valid){
            if(row is not null){var failures=Number(row,"failures")+1;Run(db,tx,"UPDATE users SET failures=$failures,locked_until=CASE WHEN $failures>=8 THEN $until ELSE locked_until END WHERE id=$id",("$id",row["id"]),("$failures",failures),("$until",Time(DateTimeOffset.UtcNow.AddMinutes(15))));}
            Audit(db,tx,"anonymous","login_failed",row is null?"unknown":Text(row,"id"),"denied",$"认证失败；来源 {ip}");tx.Commit();return null;
        }
        var id=Text(row!,"id");
        if(Number(row!,"iterations")<Iterations)SetPassword(db,tx,id,password);
        Run(db,tx,"UPDATE users SET failures=0,locked_until=NULL,last_login=$now WHERE id=$id",("$id",id),("$now",Now));
        var session=Token();var updated=UserRow(db,tx,id);
        Run(db,tx,"DELETE FROM sessions WHERE expires_at<=$now",("$now",Now));
        Run(db,tx,"INSERT INTO sessions VALUES($hash,$id,$version,$now,$expires,$ip,$agent)",("$hash",Hash(session)),("$id",id),("$version",Number(updated,"auth_version")),("$now",Now),("$expires",Time(DateTimeOffset.UtcNow.AddHours(8))),("$ip",ip),("$agent",agent[..Math.Min(agent.Length,180)]));
        Audit(db,tx,id,"login",id,"success",$"来源 {ip}");var user=User(db,tx,updated);tx.Commit();return(user,session);
    }
    public void Logout(string token){using var db=Open();Run(db,null,"DELETE FROM sessions WHERE hash=$hash",("$hash",Hash(token)));}
    public object Sessions(string userId,string current){using var db=Open();return Read(db,null,"SELECT hash,created_at,expires_at,ip,agent FROM sessions WHERE user_id=$id AND expires_at>$now ORDER BY created_at DESC",("$id",userId),("$now",Now)).Select(r=>new{id=Text(r,"hash"),createdAt=r["created_at"],expiresAt=r["expires_at"],ip=r["ip"],agent=r["agent"],current=Text(r,"hash")==Hash(current)}).ToArray();}
    public void RevokeSessions(string id,string actor,string? keep=null)
    {
        using var db=Open();using var tx=db.BeginTransaction();_=UserRow(db,tx,id);
        if(keep is null)Revoke(db,tx,id);else Run(db,tx,"DELETE FROM sessions WHERE user_id=$id AND hash<>$hash",("$id",id),("$hash",Hash(keep)));
        Audit(db,tx,actor,"sessions_revoked",id,"success",keep is null?"全部会话已撤销":"其他会话已撤销");tx.Commit();
    }
    public object Activation(string id,string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();var row=UserRow(db,tx,id);
        if(Text(row,"status")=="disabled")throw new ArgumentException("请先启用此账号再生成重置链接。");
        var token=Token();var expires=Time(DateTimeOffset.UtcNow.AddHours(24));
        Run(db,tx,"DELETE FROM activation_tokens WHERE user_id=$id OR expires_at<$now",("$id",id),("$now",Now));
        Run(db,tx,"INSERT INTO activation_tokens VALUES($hash,$id,$expires)",("$hash",Hash(token)),("$id",id),("$expires",expires));Revoke(db,tx,id);
        Audit(db,tx,actor,"activation_issued",id,"success","一次性链接已生成；24 小时有效；旧链接及会话已撤销");tx.Commit();return new{token,expiresAt=expires};
    }
    public bool Activate(string token,string password)
    {
        ValidatePassword(password);if(token.Length!=64)return false;
        using var db=Open();using var tx=db.BeginTransaction();
        var row=Read(db,tx,"SELECT u.* FROM users u JOIN activation_tokens t ON t.user_id=u.id WHERE t.hash=$hash AND t.expires_at>$now AND u.status<>'disabled'",("$hash",Hash(token)),("$now",Now)).FirstOrDefault();
        if(row is null)return false;
        var id=Text(row,"id");SetPassword(db,tx,id,password);Run(db,tx,"UPDATE users SET status='active' WHERE id=$id",("$id",id));
        Audit(db,tx,id,"password_activated",id,"success","本人通过一次性链接设置密码；保留既有 MFA");tx.Commit();return true;
    }
    public bool ChangePassword(string id,string current,string password,string? code)
    {
        ValidatePassword(password);using var db=Open();using var tx=db.BeginTransaction();var row=UserRow(db,tx,id);
        if(!Reauthenticate(db,tx,row,current,code)){tx.Commit();return false;}
        SetPassword(db,tx,id,password);Audit(db,tx,id,"password_changed",id,"success","密码已修改，所有会话撤销");tx.Commit();return true;
    }
    bool Reauthenticate(SqliteConnection db,SqliteTransaction tx,Dictionary<string,object?> row,string? password,string? code)
    {
        if(password is null||password.Length>256||!PasswordMatches(row,password)||(row["mfa"] is string&&!VerifyMfa(db,tx,row,code??""))){Audit(db,tx,Text(row,"id"),"reauth_failed",Text(row,"id"),"denied","二次认证失败");return false;}return true;
    }
    public object BeginMfa(string id,string password)
    {
        using var db=Open();using var tx=db.BeginTransaction();var row=UserRow(db,tx,id);
        if(row["mfa"] is string)throw new ArgumentException("已绑定 MFA。如需更换，请先验证身份并解除绑定。");
        if(!Reauthenticate(db,tx,row,password,null)){tx.Commit();throw new ArgumentException("身份验证失败。");}
        var secret=Base32(RandomNumberGenerator.GetBytes(20));
        Run(db,tx,"UPDATE users SET mfa_pending=$secret,mfa_pending_until=$expires WHERE id=$id",("$id",id),("$secret",protector.Protect(secret)),("$expires",Time(DateTimeOffset.UtcNow.AddMinutes(10))));
        Audit(db,tx,id,"mfa_setup_started",id,"success","");tx.Commit();return new{secret,uri=$"otpauth://totp/DBMonitor:{Uri.EscapeDataString(Text(row,"username"))}?secret={secret}&issuer=DBMonitor&digits=6&period=30"};
    }
    public object ConfirmMfa(string id,string code)
    {
        using var db=Open();using var tx=db.BeginTransaction();var row=UserRow(db,tx,id);
        if(row["mfa"] is string||row["mfa_pending"] is not string encrypted||!DateTimeOffset.TryParse(Text(row,"mfa_pending_until"),out var until)||until<=DateTimeOffset.UtcNow)throw new ArgumentException("MFA 设置已过期，请重新开始。");
        var step=TotpStep(protector.Unprotect(encrypted),code);
        if(step is null)throw new ArgumentException("动态验证码无效。");
        Run(db,tx,"UPDATE users SET mfa=$secret,mfa_step=$step,mfa_pending=NULL,mfa_pending_until=NULL,version=version+1 WHERE id=$id",("$id",id),("$secret",encrypted),("$step",step));
        Run(db,tx,"DELETE FROM recovery_codes WHERE user_id=$id",("$id",id));
        var codes=Enumerable.Range(0,10).Select(_=>Convert.ToHexString(RandomNumberGenerator.GetBytes(16))).ToArray();
        foreach(var recovery in codes)Run(db,tx,"INSERT INTO recovery_codes VALUES($hash,$id)",("$hash",Hash(recovery)),("$id",id));
        Revoke(db,tx,id);Audit(db,tx,id,"mfa_enabled",id,"success","MFA 已绑定，旧会话撤销；恢复码仅返回一次");tx.Commit();return new{recoveryCodes=codes};
    }
    public bool DisableMfa(string id,string password,string code)
    {
        using var db=Open();using var tx=db.BeginTransaction();var row=UserRow(db,tx,id);
        if(!Reauthenticate(db,tx,row,password,code)){tx.Commit();return false;}
        Run(db,tx,"UPDATE users SET mfa=NULL,mfa_pending=NULL,mfa_pending_until=NULL,mfa_step=-1,version=version+1 WHERE id=$id",("$id",id));Run(db,tx,"DELETE FROM recovery_codes WHERE user_id=$id",("$id",id));Revoke(db,tx,id);Audit(db,tx,id,"mfa_disabled",id,"success","");tx.Commit();return true;
    }
    bool VerifyMfa(SqliteConnection db,SqliteTransaction tx,Dictionary<string,object?> row,string code)
    {
        var id=Text(row,"id");var normalized=code.Replace("-","").Replace(" ","").ToUpperInvariant();
        if(normalized.Length==32)return Run(db,tx,"DELETE FROM recovery_codes WHERE user_id=$id AND hash=$hash",("$id",id),("$hash",Hash(normalized)))==1;
        var step=TotpStep(protector.Unprotect(Text(row,"mfa")),code);
        if(step is null||step<=Number(row,"mfa_step"))return false;
        Run(db,tx,"UPDATE users SET mfa_step=$step WHERE id=$id",("$step",step),("$id",id));return true;
    }
    static string Base32(byte[] bytes)
    {
        const string alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";var output=new StringBuilder();int buffer=0,bits=0;
        foreach(var value in bytes){buffer=(buffer<<8)|value;bits+=8;while(bits>=5){bits-=5;output.Append(alphabet[(buffer>>bits)&31]);}}
        if(bits>0)output.Append(alphabet[(buffer<<(5-bits))&31]);return output.ToString();
    }
    static byte[] Decode32(string text){const string alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";List<byte> bytes=[];int buffer=0,bits=0;foreach(var c in text){buffer=(buffer<<5)|alphabet.IndexOf(c);bits+=5;if(bits>=8){bits-=8;bytes.Add((byte)(buffer>>bits));}}return bytes.ToArray();}
    static long? TotpStep(string secret,string code)
    {
        if(code.Length!=6||!code.All(char.IsAsciiDigit))return null;
        var current=DateTimeOffset.UtcNow.ToUnixTimeSeconds()/30;
        foreach(var step in new[]{current,current-1,current+1}){
            var counter=BitConverter.GetBytes(step);if(BitConverter.IsLittleEndian)Array.Reverse(counter);
            var hash=HMACSHA1.HashData(Decode32(secret),counter);int offset=hash[^1]&15;int value=((hash[offset]&127)<<24)|(hash[offset+1]<<16)|(hash[offset+2]<<8)|hash[offset+3];
            if(CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes((value%1000000).ToString("D6")),Encoding.ASCII.GetBytes(code)))return step;
        }return null;
    }
    public object Recover(string username,bool resetMfa)
    {
        using(var db=Open()){using var tx=db.BeginTransaction();var row=Read(db,tx,"SELECT * FROM users WHERE username=$username",("$username",LoginName(username))).SingleOrDefault()??throw new ArgumentException("用户不存在。");
            var id=Text(row,"id");Run(db,tx,"UPDATE users SET status=CASE WHEN hash IS NULL THEN 'pending' ELSE 'active' END,failures=0,locked_until=NULL,version=version+1 WHERE id=$id",("$id",id));
            if(resetMfa){Run(db,tx,"UPDATE users SET mfa=NULL,mfa_pending=NULL,mfa_pending_until=NULL,mfa_step=-1 WHERE id=$id",("$id",id));Run(db,tx,"DELETE FROM recovery_codes WHERE user_id=$id",("$id",id));}
            Revoke(db,tx,id);Audit(db,tx,"local-recovery","account_recovered",id,"success",resetMfa?"本机管理员恢复账号并重置 MFA":"本机管理员恢复账号");tx.Commit();
        }
        using var lookup=Open();var user=Read(lookup,null,"SELECT id FROM users WHERE username=$name",("$name",LoginName(username))).Single();return Activation(Text(user,"id"),"local-recovery");
    }
}
