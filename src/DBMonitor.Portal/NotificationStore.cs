using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace DBMonitor.Portal;

public sealed partial class AlertStore
{
    public List<ChannelSettings> Channels(bool includeSecret=false)
    {
        using var db=Open();
        return Read(db,null,"SELECT c.config,c.secret,m.certificate FROM channels c LEFT JOIN channel_material m ON m.id=c.id ORDER BY c.id").Select(r=>
            AlertJson.Read<ChannelSettings>((string)r["config"]!) with {
                SecretSet=r["secret"] is string, Secret=includeSecret&&r["secret"] is string s?protector.Unprotect(s):null,
                CertificateSet=r["certificate"] is string, CertificateBase64=includeSecret&&r["certificate"] is string c?protector.Unprotect(c):null,
                CertificatePassword=null,ClearSecret=false,ClearCertificate=false
            }).ToList();
    }
    public ChannelSettings CreateMailChannel(string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();
        if(Convert.ToInt32(Read(db,tx,"SELECT COUNT(*) n FROM channels").Single()["n"])>=21)throw new ArgumentException("最多保存 20 个邮件配置。");
        var channel=new ChannelSettings{Id="email-"+Guid.NewGuid().ToString("N"),Name="新邮件配置"};
        Run(db,tx,"INSERT INTO channels VALUES($id,$config,NULL)",("$id",channel.Id),("$config",AlertJson.Write(channel)));
        Audit(db,tx,actor,"mail_channel_created",channel.Id);tx.Commit();return channel;
    }
    public void SaveChannel(ChannelSettings channel,string actor)
    {
        channel.Validate(false);
        using var db=Open();using var tx=db.BeginTransaction();
        var row=Read(db,tx,"SELECT c.config,c.secret,m.certificate FROM channels c LEFT JOIN channel_material m ON m.id=c.id WHERE c.id=$id",("$id",channel.Id)).FirstOrDefault()??throw new ArgumentException("未知通道。");
        var old=AlertJson.Read<ChannelSettings>((string)row["config"]!);
        if(channel.Version!=old.Version)throw new AccessConflictException("邮件配置已被修改，请重新加载后编辑。");
        var changedIdentity=(old.OAuth||channel.OAuth) && (old.Provider!=channel.Provider||old.Cloud!=channel.Cloud||old.TenantId!=channel.TenantId||old.ClientId!=channel.ClientId);
        var changedSmtp=old.Provider=="smtp"&&channel.Provider=="smtp"&&(!old.Host.Equals(channel.Host,StringComparison.OrdinalIgnoreCase)||old.Username!=channel.Username);
        var secret=channel.ClearSecret||changedIdentity||changedSmtp?null:row["secret"] as string;
        var certificate=channel.ClearCertificate||changedIdentity?null:row["certificate"] as string;
        if(!string.IsNullOrEmpty(channel.Secret))secret=protector.Protect(channel.Secret);
        string? thumb=certificate is null?null:old.CertificateThumbprint;
        DateTimeOffset? expiry=certificate is null?null:old.CertificateExpiresAt;
        if(!string.IsNullOrEmpty(channel.CertificateBase64))
        {
            try
            {
                using var c=X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(channel.CertificateBase64),channel.CertificatePassword,X509KeyStorageFlags.EphemeralKeySet|X509KeyStorageFlags.Exportable);
                using var key=c.GetRSAPrivateKey();
                if(key is null||key.KeySize<2048||c.NotBefore.ToUniversalTime()>DateTime.UtcNow||c.NotAfter.ToUniversalTime()<=DateTime.UtcNow)throw new CryptographicException();
                certificate=protector.Protect(Convert.ToBase64String(c.Export(X509ContentType.Pkcs12,"")));thumb=c.Thumbprint;expiry=c.NotAfter.ToUniversalTime();
            }
            catch(Exception e) when(e is CryptographicException or FormatException){throw new ArgumentException("应用证书无效：需包含至少 2048 位 RSA 私钥的有效 PFX/P12，且密码正确。");}
        }
        var clean=channel with {Version=old.Version+1,Secret=null,SecretSet=secret is not null,ClearSecret=false,CertificateBase64=null,CertificatePassword=null,CertificateSet=certificate is not null,CertificateThumbprint=thumb,CertificateExpiresAt=expiry,ClearCertificate=false};
        clean.Validate(clean.Enabled);
        Run(db,tx,"UPDATE channels SET config=$json,secret=$secret WHERE id=$id",("$id",clean.Id),("$json",AlertJson.Write(clean)),("$secret",secret));
        Run(db,tx,"INSERT INTO channel_material VALUES($id,$certificate) ON CONFLICT(id) DO UPDATE SET certificate=excluded.certificate",("$id",clean.Id),("$certificate",certificate));
        Audit(db,tx,actor,"channel_updated",clean.Id);tx.Commit();
    }
    public void DeleteMailChannel(string id,long version,string actor)
    {
        if(id is "email" or "sms")throw new ArgumentException("默认邮件和短信配置请停用，不可删除。");
        using var db=Open();using var tx=db.BeginTransaction();
        var row=Read(db,tx,"SELECT config FROM channels WHERE id=$id",("$id",id)).FirstOrDefault()??throw new ArgumentException("配置不存在。");
        if(AlertJson.Read<ChannelSettings>((string)row["config"]!).Version!=version)throw new AccessConflictException("配置已变化，请重新加载。");
        Run(db,tx,"UPDATE deliveries SET status='skipped',result_code='channel_deleted',updated_at=$now WHERE channel_id=$id AND status='queued'",("$id",id),("$now",AlertJson.Time(DateTimeOffset.UtcNow)));
        Run(db,tx,"DELETE FROM channel_material WHERE id=$id;DELETE FROM channels WHERE id=$id;DELETE FROM notification_probes WHERE id=$id",("$id",id));
        Audit(db,tx,actor,"mail_channel_deleted",id);tx.Commit();
    }
    public void SaveMailProbe(MailProbeReport report,string actor)
    {
        using var db=Open();using var tx=db.BeginTransaction();
        Run(db,tx,"INSERT INTO notification_probes VALUES($id,$report) ON CONFLICT(id) DO UPDATE SET report=excluded.report",("$id",report.ChannelId),("$report",AlertJson.Write(report)));
        Audit(db,tx,actor,"mail_connection_checked",report.ChannelId);tx.Commit();
    }
    public object MailStatus()
    {
        using var db=Open();return new {
            probes=Read(db,null,"SELECT report FROM notification_probes").Select(r=>AlertJson.Read<MailProbeReport>((string)r["report"]!)),
            recent=Read(db,null,"SELECT channel_id,status,result_code,updated_at FROM deliveries WHERE rowid IN(SELECT MAX(rowid) FROM deliveries GROUP BY channel_id)")
        };
    }
    public bool DeferForMailRate(DeliveryWork work,ChannelSettings channel)
    {
        if(!channel.IsEmail)return false;
        using var db=Open();var since=AlertJson.Time(DateTimeOffset.UtcNow.AddMinutes(-1));
        var n=Convert.ToInt32(Read(db,null,"SELECT COUNT(*) n FROM deliveries WHERE channel_id=$id AND (status IN('submitted','unknown','failed') OR (status='queued' AND attempts>0 AND result_code!='local_rate_limit')) AND updated_at>$since",("$id",channel.Id),("$since",since)).Single()["n"]);
        if(n<channel.RatePerMinute)return false;
        Run(db,null,"UPDATE deliveries SET status='queued',attempts=attempts-1,next_attempt=$next,result_code='local_rate_limit' WHERE id=$id AND status='sending'",("$id",work.Id),("$next",AlertJson.Time(DateTimeOffset.UtcNow.AddSeconds(30))));return true;
    }
}
