using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DBMonitor.Portal;

public sealed class MailTransportException(DeliveryResult result):Exception(result.Code)
{
    public DeliveryResult Result { get; }=result;
}

public sealed class MailTransports : IDisposable
{
    readonly Func<ChannelSettings,HttpClient> clientFactory;
    readonly Dictionary<string,(string Token,DateTimeOffset Until)> tokens=[];
    readonly SemaphoreSlim tokenGate=new(1,1);
    public MailTransports(Func<ChannelSettings,HttpClient>? clientFactory=null)=>this.clientFactory=clientFactory??CreateHttp;
    public static bool ValidateCertificate(ChannelSettings channel,X509Certificate? certificate,X509Chain? provided,SslPolicyErrors errors)
    {
        if(errors==SslPolicyErrors.None)return true;
        if(errors!=SslPolicyErrors.RemoteCertificateChainErrors||certificate is null||channel.CaPem.Length==0)return false;
        var roots=new X509Certificate2Collection();
        try
        {
            roots.ImportFromPem(channel.CaPem);using var chain=new X509Chain();
            chain.ChainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust;chain.ChainPolicy.CustomTrustStore.AddRange(roots);
            chain.ChainPolicy.RevocationMode=X509RevocationMode.NoCheck;
            if(provided is not null)foreach(var element in provided.ChainElements)chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            using var leaf=X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());return chain.Build(leaf);
        }
        catch(CryptographicException){return false;}
        finally{foreach(var c in roots)c.Dispose();}
    }
    static HttpClient CreateHttp(ChannelSettings channel)
    {
        var handler=new HttpClientHandler{AllowAutoRedirect=false,UseProxy=channel.ProxyUrl.Length>0};
        if(channel.ProxyUrl.Length>0)handler.Proxy=new WebProxy(channel.ProxyUrl);
        if(channel.CaPem.Length>0)handler.ServerCertificateCustomValidationCallback=(_,cert,chain,errors)=>ValidateCertificate(channel,cert,chain,errors);
        return new HttpClient(handler){Timeout=TimeSpan.FromSeconds(20)};
    }
    static string B64(byte[] value)=>Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
    public static string ClientAssertion(ChannelSettings channel,DateTimeOffset now)
    {
        using var cert=X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(channel.CertificateBase64??throw new ArgumentException("缺少证书。")),"",X509KeyStorageFlags.EphemeralKeySet);
        using var rsa=cert.GetRSAPrivateKey()??throw new CryptographicException();
        if(cert.NotAfter.ToUniversalTime()<=now.UtcDateTime||cert.NotBefore.ToUniversalTime()>now.UtcDateTime)throw new MailTransportException(new("failed","oauth_certificate_expired"));
        var header=B64(JsonSerializer.SerializeToUtf8Bytes(new{alg="RS256",typ="JWT",x5t=B64(SHA1.HashData(cert.RawData))}));
        var payload=B64(JsonSerializer.SerializeToUtf8Bytes(new{aud=channel.TokenUrl,iss=channel.ClientId,sub=channel.ClientId,jti=Guid.NewGuid().ToString(),nbf=now.AddMinutes(-1).ToUnixTimeSeconds(),exp=now.AddMinutes(5).ToUnixTimeSeconds()}));
        var input=header+"."+payload;return input+"."+B64(rsa.SignData(Encoding.ASCII.GetBytes(input),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
    }
    static async Task<JsonDocument> ReadJson(HttpResponseMessage response,CancellationToken cancel)
    {
        await using var stream=await response.Content.ReadAsStreamAsync(cancel);using var reader=new StreamReader(stream);
        var buffer=new char[65537];var length=await reader.ReadBlockAsync(buffer.AsMemory(),cancel);
        if(length>65536)throw new MailTransportException(new("failed","oauth_response_too_large"));
        return JsonDocument.Parse(buffer.AsMemory(0,length));
    }
    static int? RetryAfter(HttpResponseMessage response)
    {
        var value=response.Headers.RetryAfter?.Delta?.TotalSeconds??(response.Headers.RetryAfter?.Date-DateTimeOffset.UtcNow)?.TotalSeconds;
        return value is null?null:(int)Math.Clamp(Math.Ceiling(value.Value),1,86400);
    }
    public async Task<string> Token(ChannelSettings channel,CancellationToken cancel,bool refresh=false)
    {
        var key=channel.Id+"|"+channel.Version+"|"+channel.Cloud+"|"+channel.TenantId+"|"+channel.ClientId+"|"+channel.Scope+"|"+channel.CredentialType;
        await tokenGate.WaitAsync(cancel);
        try
        {
            if(!refresh&&tokens.TryGetValue(key,out var cached)&&cached.Until>DateTimeOffset.UtcNow.AddMinutes(2))return cached.Token;
            foreach(var old in tokens.Keys.Where(k=>k.StartsWith(channel.Id+"|",StringComparison.Ordinal)).ToArray())tokens.Remove(old);
            if(tokens.Count>=20)tokens.Clear();
            var form=new Dictionary<string,string>{{"client_id",channel.ClientId},{"scope",channel.Scope},{"grant_type","client_credentials"}};
            if(channel.CredentialType=="certificate") {form["client_assertion_type"]="urn:ietf:params:oauth:client-assertion-type:jwt-bearer";form["client_assertion"]=ClientAssertion(channel,DateTimeOffset.UtcNow);}
            else form["client_secret"]=channel.Secret??throw new ArgumentException("缺少客户端密钥。");
            using var client=clientFactory(channel);using var request=new HttpRequestMessage(HttpMethod.Post,channel.TokenUrl){Content=new FormUrlEncodedContent(form)};
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);
            if(response.StatusCode==HttpStatusCode.TooManyRequests||(int)response.StatusCode>=500)throw new MailTransportException(new("retry","oauth_service_unavailable",RetryAfterSeconds:RetryAfter(response)));
            if(!response.IsSuccessStatusCode)throw new MailTransportException(new("failed",response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized?"oauth_credentials_or_tenant_invalid":"oauth_http_"+(int)response.StatusCode));
            using var body=await ReadJson(response,cancel);
            if(!body.RootElement.TryGetProperty("access_token",out var t)||t.ValueKind!=JsonValueKind.String||t.GetString() is not {Length:>0 and <=32768} token||token.Any(char.IsControl)||
                !body.RootElement.TryGetProperty("expires_in",out var exp)||!exp.TryGetInt32(out var seconds)||seconds is <1 or >86400)
                throw new MailTransportException(new("failed","oauth_invalid_response"));
            tokens[key]=(token,DateTimeOffset.UtcNow.AddSeconds(seconds));return token;
        }
        finally{tokenGate.Release();}
    }
    static string Status(string value)=>value=="firing"?"告警触发":value=="resolved"?"告警恢复":"通道测试";
    public static string Body(AlertMessage message)=>$"状态：{Status(message.Transition)}\n级别：{message.Severity}\n对象：{message.Target}\n规则：{message.Rule}\n时间（UTC）：{message.Time:O}\n详情：{message.Detail}\n告警编号：{message.IncidentId}\n通知编号：{message.DeliveryId}\n";
    public static string Subject(AlertMessage message)=>$"[DB Monitor][{Status(message.Transition)}] {message.Target} · {message.Rule}";
    static string Body(ChannelSettings channel,AlertMessage message)=>Body(message)+(channel.PortalUrl.Length>0?"Portal（登录后按告警编号查询）："+channel.PortalUrl+"\n":"");
    async Task Authenticate(SmtpClient client,ChannelSettings channel,CancellationToken cancel)
    {
        if(channel.Provider=="smtp-oauth")await client.AuthenticateAsync(new SaslMechanismOAuth2(channel.From,await Token(channel,cancel)),cancel);
        else if(channel.Authentication=="password")await client.AuthenticateAsync(channel.Username,channel.Secret??throw new ArgumentException("缺少 SMTP 密码。"),cancel);
    }
    SmtpClient Smtp(ChannelSettings channel)
    {
        var smtp=new SmtpClient{Timeout=20000,CheckCertificateRevocation=false};
        if(channel.CaPem.Length>0)smtp.ServerCertificateValidationCallback=(_,cert,chain,errors)=>ValidateCertificate(channel,cert,chain,errors);
        return smtp;
    }
    public async Task<DeliveryResult> Send(ChannelSettings channel,string recipient,AlertMessage message,CancellationToken cancel)
    {
        var phase="configuration";
        try
        {
            channel.Validate(true);
            if(channel.Provider=="graph")
            {
                phase="oauth";var token=await Token(channel,cancel);using var client=clientFactory(channel);
                for(var attempt=0;attempt<2;attempt++)
                {
                    using var request=new HttpRequestMessage(HttpMethod.Post,channel.GraphBase+"/v1.0/users/"+Uri.EscapeDataString(channel.From)+"/sendMail");
                    request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);request.Headers.Add("client-request-id",message.DeliveryId);
                    request.Content=new StringContent(JsonSerializer.Serialize(new{message=new{subject=Subject(message),body=new{contentType="Text",content=Body(channel,message)},toRecipients=new[]{new{emailAddress=new{address=recipient}}},internetMessageHeaders=new[]{new{name="x-dbmonitor-notification-id",value=message.DeliveryId}}},saveToSentItems=true}),Encoding.UTF8,"application/json");
                    phase="send";using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);
                    var requestId=response.Headers.TryGetValues("request-id",out var ids)?ids.FirstOrDefault():null;
                    if(requestId?.Length>128||requestId?.Any(char.IsControl)==true)requestId=null;
                    if(response.StatusCode==HttpStatusCode.Accepted)return new("submitted","graph_accepted",requestId);
                    if(response.StatusCode==HttpStatusCode.Unauthorized&&attempt==0){phase="oauth";token=await Token(channel,cancel,true);continue;}
                    if(response.StatusCode==HttpStatusCode.TooManyRequests)return new("retry","graph_rate_limited",requestId,RetryAfter(response));
                    if((int)response.StatusCode>=500||(int)response.StatusCode is >=200 and <300)return new("unknown","graph_result_unknown",requestId);
                    return new("failed",response.StatusCode==HttpStatusCode.Forbidden?"graph_sender_permission_denied":"graph_http_"+(int)response.StatusCode,requestId);
                }
                return new("failed","graph_authentication_failed");
            }
            using var smtp=Smtp(channel);phase="connect";
            await smtp.ConnectAsync(channel.Host,channel.Port,channel.Tls=="tls"?SecureSocketOptions.SslOnConnect:SecureSocketOptions.StartTls,cancel);
            phase="authentication";await Authenticate(smtp,channel,cancel);
            var mail=new MimeMessage();mail.From.Add(new MailboxAddress(channel.DisplayName,channel.From));mail.To.Add(MailboxAddress.Parse(recipient));
            mail.Subject=Subject(message);mail.MessageId=message.DeliveryId+"@dbmonitor.local";mail.Body=new TextPart("plain"){Text=Body(channel,message)};
            phase="send";await smtp.SendAsync(mail,cancel);
            try{await smtp.DisconnectAsync(true,cancel);}catch{/* Acceptance is final even if QUIT fails. */}
            return new("submitted","smtp_accepted",mail.MessageId);
        }
        catch(Exception e) { return Failure(e,phase); }
    }
    public static DeliveryResult Failure(Exception e,string phase)=>e switch
    {
        MailTransportException m=>m.Result,
        MailKit.Security.AuthenticationException=>new("failed","smtp_authentication_failed"),
        SmtpCommandException s=>new((int)s.StatusCode is >=400 and <500?"retry":"failed","smtp_"+(int)s.StatusCode),
        SslHandshakeException=>new("failed","tls_validation_failed"),
        System.Security.Authentication.AuthenticationException=>new("failed","tls_validation_failed"),
        HttpRequestException h when h.HttpRequestError==HttpRequestError.SecureConnectionError=>new("failed","tls_validation_failed"),
        HttpRequestException h when h.HttpRequestError==HttpRequestError.NameResolutionError=>new("failed","dns_failed"),
        SocketException s when s.SocketErrorCode==SocketError.HostNotFound=>new("failed","dns_failed"),
        ArgumentException=>new("failed","configuration_invalid"),
        CryptographicException=>new("failed","oauth_certificate_invalid"),
        NotSupportedException=>new("failed","smtp_required_capability_missing"),
        _=>new(phase=="send"?"unknown":"failed",phase=="send"?"send_result_unknown":phase+"_failed")
    };
    public async Task<MailProbeReport> Probe(ChannelSettings channel,CancellationToken cancel)
    {
        var steps=new List<MailProbeStep>();var phase="configuration";
        try
        {
            // Probe does not require real recipients and never invokes a mail-send operation.
            (channel with {Recipients=["connection-check@example.invalid"]}).Validate(true);
            if(!channel.IsEmail)throw new ArgumentException("此检查仅用于邮件。");
            steps.Add(new(phase,"ok","configuration_valid"));
            var uri=channel.OAuth?new Uri(channel.ProxyUrl.Length>0?channel.ProxyUrl:channel.Authority):null;
            var host=uri?.Host??channel.Host;var port=uri?.Port??channel.Port;
            phase="dns";await Dns.GetHostAddressesAsync(host,cancel);steps.Add(new(phase,"ok","dns_resolved"));
            phase="tcp";using(var tcp=new TcpClient())await tcp.ConnectAsync(host,port,cancel);steps.Add(new(phase,"ok","tcp_connected"));
            if(channel.OAuth){phase="oauth_https";await Token(channel,cancel,true);steps.Add(new(phase,"ok","oauth_token_acquired"));}
            if(channel.Provider=="graph")
            {
                phase="graph_https";using var http=clientFactory(channel);
                using var request=new HttpRequestMessage(HttpMethod.Head,channel.GraphBase+"/v1.0/$metadata");
                using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);
                if((int)response.StatusCode>=500 || (int)response.StatusCode is >=300 and <400)throw new HttpRequestException();
                steps.Add(new(phase,"ok","graph_https_reachable"));
            }
            if(channel.Provider!="graph")
            {
                using var smtp=Smtp(channel);phase="tls_smtp";await smtp.ConnectAsync(channel.Host,channel.Port,channel.Tls=="tls"?SecureSocketOptions.SslOnConnect:SecureSocketOptions.StartTls,cancel);steps.Add(new(phase,"ok","tls_smtp_connected"));
                phase="authentication";await Authenticate(smtp,channel,cancel);steps.Add(new(phase,"ok",channel.Provider=="smtp-oauth"?"smtp_oauth_authenticated":channel.Authentication=="none"?"relay_no_credentials":"smtp_authenticated"));
                try{await smtp.DisconnectAsync(true,cancel);}catch{ }
            }
            return new(channel.Id,channel.Version,DateTimeOffset.UtcNow,true,steps);
        }
        catch(Exception e){steps.Add(new(phase,"failed",Failure(e,phase).Code));return new(channel.Id,channel.Version,DateTimeOffset.UtcNow,false,steps);}
    }
    public void Dispose()=>tokenGate.Dispose();
}
