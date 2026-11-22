using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MimeKit;

namespace DBMonitor.Portal;

public sealed record ChannelSettings
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long Version { get; init; }
    public bool Enabled { get; init; }
    public string Provider { get; init; } = "smtp";
    public string Preset { get; init; } = "custom";
    public string AuthMode { get; init; } = "auto";
    public string MinimumSeverity { get; init; } = "warning";
    public bool Recovery { get; init; } = true;
    public string Host { get; init; } = "";
    public int Port { get; init; } = 587;
    public string Tls { get; init; } = "starttls";
    public string Username { get; init; } = "";
    public string From { get; init; } = "";
    public string DisplayName { get; init; } = "DB Monitor";
    public string PortalUrl { get; init; } = "";
    public string Cloud { get; init; } = "global";
    public string TenantId { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string CredentialType { get; init; } = "certificate";
    public DateTimeOffset? SecretExpiresAt { get; init; }
    public string? CertificateBase64 { get; init; }
    public string? CertificatePassword { get; init; }
    public bool CertificateSet { get; init; }
    public bool ClearCertificate { get; init; }
    public string? CertificateThumbprint { get; init; }
    public DateTimeOffset? CertificateExpiresAt { get; init; }
    public string CaPem { get; init; } = "";
    public string ProxyUrl { get; init; } = "";
    public string GatewayUrl { get; init; } = "";
    public string Template { get; init; } = "";
    public List<string> Recipients { get; init; } = [];
    public List<string> TargetIds { get; init; } = [];
    public List<string> Environments { get; init; } = [];
    public int RatePerMinute { get; init; } = 30;
    public int ExpiryMinutes { get; init; } = 15;
    public string? Secret { get; init; }
    public bool SecretSet { get; init; }
    public bool ClearSecret { get; init; }
    [JsonIgnore] public bool IsEmail => Id != "sms";
    [JsonIgnore] public bool OAuth => IsEmail && Provider is "graph" or "smtp-oauth";
    [JsonIgnore] public string Authentication => AuthMode == "auto" ? (Username.Length == 0 ? "none" : "password") : AuthMode;
    [JsonIgnore] public string GraphBase => Cloud == "china" ? "https://microsoftgraph.chinacloudapi.cn" : "https://graph.microsoft.com";
    [JsonIgnore] public string Authority => Cloud == "china" ? "https://login.chinacloudapi.cn" : "https://login.microsoftonline.com";
    [JsonIgnore] public string TokenUrl => Authority + "/" + TenantId + "/oauth2/v2.0/token";
    [JsonIgnore] public string Scope => Provider == "graph" ? GraphBase + "/.default" : "https://outlook.office365.com/.default";
    public bool Matches(string targetId, string? environment) =>
        (TargetIds.Count == 0 || TargetIds.Contains(targetId, StringComparer.Ordinal)) &&
        (Environments.Count == 0 || Environments.Contains(environment ?? "", StringComparer.Ordinal));
    public void Validate(bool ready)
    {
        if (Id is not ("email" or "sms") && !Regex.IsMatch(Id, "^email-[a-f0-9]{32}$")) throw new ArgumentException("邮件配置标识无效。");
        if (new[]{Name,Host,Username,From,DisplayName,PortalUrl,TenantId,ClientId,GatewayUrl,Template,ProxyUrl,Preset}.Any(s=>s is null||s.Length>512||s.Any(char.IsControl)) || Name.Length>80 || Version<0 ||
            MinimumSeverity is not ("warning" or "critical") || Provider is not ("smtp" or "graph" or "smtp-oauth") || AuthMode is not ("auto" or "none" or "password") ||
            Cloud is not ("global" or "china") || CredentialType is not ("certificate" or "secret") || Tls is not ("starttls" or "tls") || Port is <1 or >65535 ||
            RatePerMinute is <1 or >120 || ExpiryMinutes is <1 or >1440 || Secret?.Length>4096 || CertificateBase64?.Length>65536 || CertificatePassword?.Length>1024 || CaPem is null || CaPem.Length>16384)
            throw new ArgumentException("邮件配置格式或范围无效。");
        if (Recipients is null || Recipients.Count>20 || Recipients.Any(r=>r is null||r.Length>254) || Recipients.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Recipients.Count ||
            TargetIds is null || Environments is null || TargetIds.Count>100 || Environments.Count>100 || TargetIds.Concat(Environments).Any(v=>string.IsNullOrWhiteSpace(v)||v.Length>128||v.Any(char.IsControl)))
            throw new ArgumentException("收件人最多 20 个，范围列表最多 100 项，且不能重复或为空。");
        foreach (var r in Recipients)
            if (IsEmail ? !ValidMailbox(r) : !Regex.IsMatch(r,"^\\+[1-9][0-9]{6,14}$")) throw new ArgumentException("收件人地址无效。");
        if (From.Length>0 && !ValidMailbox(From)) throw new ArgumentException("发件人邮箱格式无效。");
        if (PortalUrl.Length>0 && (!Uri.TryCreate(PortalUrl,UriKind.Absolute,out var portal)||portal.Scheme!="https"||portal.UserInfo!=""||portal.Query!=""||portal.Fragment!="")) throw new ArgumentException("Portal 链接须使用 HTTPS，不包含账号、查询参数或片段。");
        if (Host.Length>0 && Uri.CheckHostName(Host)==UriHostNameType.Unknown) throw new ArgumentException("SMTP 地址只填写主机名或 IP。");
        if (GatewayUrl.Length>0 && (!Uri.TryCreate(GatewayUrl,UriKind.Absolute,out var g)||g.Scheme!="https"||g.UserInfo!=""||g.Fragment!=""||g.Query!="")) throw new ArgumentException("短信网关须使用 HTTPS，不包含凭据或查询参数。");
        if (ProxyUrl.Length>0 && (!OAuth || !Uri.TryCreate(ProxyUrl,UriKind.Absolute,out var proxy) || proxy.Scheme!="http" || proxy.UserInfo!="" || proxy.AbsolutePath!="/" || proxy.Query!="" || proxy.Fragment!=""))
            throw new ArgumentException("HTTP CONNECT 代理仅用于 M365 HTTPS，不填写账号、路径或查询参数；SMTP 使用直连。");
        if (OAuth)
        {
            if ((TenantId.Length>0&&!Guid.TryParse(TenantId,out _))||(ClientId.Length>0&&!Guid.TryParse(ClientId,out _))) throw new ArgumentException("租户和应用 ID 必须是 GUID。");
            if (Provider=="smtp-oauth" && (Cloud!="global" || (Host.Length>0&&!Host.Equals("smtp.office365.com",StringComparison.OrdinalIgnoreCase)) || Port!=587 || Tls!="starttls"))
                throw new ArgumentException("SMTP OAuth 当前使用全球版 smtp.office365.com:587＋STARTTLS；世纪互联请选择 Graph。");
        }
        if (CaPem.Length>0) { try { var ca=new X509Certificate2Collection();ca.ImportFromPem(CaPem);if(ca.Count==0||ca.Count>8)throw new CryptographicException();foreach(var c in ca)c.Dispose(); } catch(CryptographicException){throw new ArgumentException("CA 文件须为 PEM 格式的证书，最多八张，不包含私钥。");} if(CaPem.Contains("PRIVATE KEY",StringComparison.Ordinal))throw new ArgumentException("信任 CA 文件不得包含私钥。"); }
        if (!ready) return;
        if (Recipients.Count==0) throw new ArgumentException("请填写至少一个收件人。");
        if (!IsEmail) { if(GatewayUrl==""||!SecretSet)throw new ArgumentException("请填写短信网关和令牌。");return; }
        if (From=="") throw new ArgumentException("请填写发件邮箱。");
        if (OAuth)
        {
            if(!Guid.TryParse(TenantId,out _)||!Guid.TryParse(ClientId,out _))throw new ArgumentException("请填写租户 ID 和应用 ID。");
            if(CredentialType=="certificate" ? !CertificateSet : !SecretSet)throw new ArgumentException("请配置应用证书或客户端密钥。");
            if(CredentialType=="certificate"&&CertificateExpiresAt<=DateTimeOffset.UtcNow || CredentialType=="secret"&&SecretExpiresAt<=DateTimeOffset.UtcNow)throw new ArgumentException("应用凭据已到期，请更新。");
        }
        else if(Host=="" || (Authentication=="password" && (Username==""||!SecretSet)))throw new ArgumentException("请填写 SMTP 地址，以及认证所需的账户和密码/授权码。");
    }
    static bool ValidMailbox(string r)=>!r.Any(char.IsControl)&&MailboxAddress.TryParse(r,out var a)&&a.Address==r;
}

public sealed record MailProbeStep(string Stage,string Status,string Code);
public sealed record MailProbeReport(string ChannelId,long Version,DateTimeOffset At,bool Success,IReadOnlyList<MailProbeStep> Steps,string Note="连接检查不会发送邮件，也不能确认发件权限或最终送达；需由管理员发送测试邮件验证。");
