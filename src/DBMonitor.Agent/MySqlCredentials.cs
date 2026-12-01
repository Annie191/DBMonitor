using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using DBMonitor.Contracts;

namespace DBMonitor.Agent;

public sealed record MySqlCredential(string Username,string Password,string? CaFile=null);
public interface IMySqlCredentialStore { MySqlCredential Read(string reference); }

// Machine DPAPI permits a provisioned Windows service identity to read the same blob.
// The protected directory DACL is the access boundary; passwords never enter assignments.
public sealed class DpapiMySqlCredentialStore(string directory) : IMySqlCredentialStore
{
    public MySqlCredential Read(string reference)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("MySQL credentials require Windows DPAPI.");
        if(!CredentialReference.Valid(reference))throw new ArgumentException("Invalid credential reference.");
        var bytes=ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(directory,reference+".dpapi")),null,DataProtectionScope.LocalMachine);
        try{return JsonSerializer.Deserialize<MySqlCredential>(bytes,Wire.Json)??throw new ArgumentException("Invalid credential.");}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    [SupportedOSPlatform("windows")]
    public void Save(string reference,MySqlCredential credential,string? serviceAccount)
    {
        if(!CredentialReference.Valid(reference)||string.IsNullOrWhiteSpace(credential.Username)||string.IsNullOrEmpty(credential.Password))throw new ArgumentException("Invalid credential.");
        Directory.CreateDirectory(directory);
        if((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)throw new IOException("Credential directory must not be a reparse point.");
        var security=new DirectorySecurity();security.SetAccessRuleProtection(true,false);
        foreach(var sid in new[]{new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null),WindowsIdentity.GetCurrent().User!})
            security.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        if(!string.IsNullOrWhiteSpace(serviceAccount))security.AddAccessRule(new FileSystemAccessRule(new NTAccount(serviceAccount),FileSystemRights.ReadAndExecute,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
        var plain=JsonSerializer.SerializeToUtf8Bytes(credential,Wire.Json);
        var file=Path.Combine(directory,reference+".dpapi");
        var temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllBytes(temp,ProtectedData.Protect(plain,null,DataProtectionScope.LocalMachine));File.Move(temp,file,true);}
        finally{CryptographicOperations.ZeroMemory(plain);if(File.Exists(temp))File.Delete(temp);}
    }
}
public static class MySqlCredentialCommand
{
    public static int Run(string[] args)
    {
        if(!OperatingSystem.IsWindows()){Console.Error.WriteLine("Credential provisioning requires Windows.");return 1;}
        string? Value(string flag){var i=Array.IndexOf(args,flag);return i>=0&&i+1<args.Length?args[i+1]:null;}
        try{
            var reference=Value("--store-mysql-credential")??throw new ArgumentException();
            var directory=Value("--credential-directory")??throw new ArgumentException();
            if(!Path.IsPathFullyQualified(directory))throw new ArgumentException();
            var ca=Value("--mysql-ca");if(ca is not null&&(!Path.IsPathFullyQualified(ca)||!File.Exists(ca)))throw new ArgumentException();
            Console.Write("MySQL monitoring username: ");var username=Console.ReadLine()??"";
            Console.Write("MySQL monitoring password: ");var password="";
            if(Console.IsInputRedirected)throw new ArgumentException("Interactive secure input required.");
            while(true){var key=Console.ReadKey(true);if(key.Key==ConsoleKey.Enter)break;if(key.Key==ConsoleKey.Backspace){if(password.Length>0)password=password[..^1];}else if(!char.IsControl(key.KeyChar))password+=key.KeyChar;}
            Console.WriteLine();new DpapiMySqlCredentialStore(directory).Save(reference,new(username,password,ca),Value("--credential-service-account"));
            Console.WriteLine("Credential protected. Provision this reference on every assigned Agent; restart Agent after rotation.");return 0;
        }catch(Exception e){Console.Error.WriteLine($"Credential provisioning failed ({e.GetType().Name}).");return 1;}
    }
}
