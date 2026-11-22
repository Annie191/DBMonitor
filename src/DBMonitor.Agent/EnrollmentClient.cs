using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DBMonitor.Contracts;

namespace DBMonitor.Agent;

public sealed class EnrollmentClient(AgentOptions options,HttpClient http,DiagnosticLog log)
{
    string? lastState;
    bool approved;
    public async Task<bool> Ready(CancellationToken cancellation)
    {
        if(options.EnrollmentCodeFile is null||approved)return true;
        var marker=Path.Combine(options.DataDirectory,"enrollment-approved.json");
        var identity=options.CollectorId+"@"+options.ReceiverUrl.TrimEnd('/');
        try
        {
            if(File.Exists(marker)&&JsonSerializer.Deserialize<string>(await File.ReadAllTextAsync(marker,cancellation))==identity){approved=true;return true;}
            using var statusResponse=await http.GetAsync(options.ReceiverUrl.TrimEnd('/')+"/api/v1/enrollments/"+Uri.EscapeDataString(options.CollectorId),cancellation);
            EnrollmentStatus? status=null;
            if(statusResponse.IsSuccessStatusCode)status=await Read(statusResponse,cancellation);
            else if(statusResponse.StatusCode==HttpStatusCode.NotFound)
            {
                if(!File.Exists(options.EnrollmentCodeFile)){State("code_missing");return false;}
                var code=(await File.ReadAllTextAsync(options.EnrollmentCodeFile,cancellation)).Trim();
                if(code.Length!=64||!code.All(Uri.IsHexDigit)){State("code_invalid");return false;}
                using var request=new HttpRequestMessage(HttpMethod.Post,options.ReceiverUrl.TrimEnd('/')+"/api/v1/enrollments");
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",code);
                request.Content=JsonContent.Create(new EnrollmentRequest(options.CollectorId,Environment.MachineName,AgentVersion.Current,http.DefaultRequestHeaders.Authorization!.Parameter!),options:Wire.Json);
                using var response=await http.SendAsync(request,cancellation);
                if(!response.IsSuccessStatusCode){State("registration_http_"+(int)response.StatusCode);return false;}
                status=await Read(response,cancellation);
            }
            else {State("status_http_"+(int)statusResponse.StatusCode);return false;}
            if(status?.CollectorId!=options.CollectorId||status.Status is not("pending" or "approved" or "rejected" or "expired"))throw new ArgumentException("Invalid enrollment response.");
            State(status.Status);
            if(status.Status!="approved")return false;
            await File.WriteAllTextAsync(marker+".tmp",JsonSerializer.Serialize(identity),cancellation);File.Move(marker+".tmp",marker,true);approved=true;return true;
        }
        catch(Exception e) when(!cancellation.IsCancellationRequested){State("error_"+e.GetType().Name);return false;}
    }
    static async Task<EnrollmentStatus?> Read(HttpResponseMessage response,CancellationToken cancellation){await response.Content.LoadIntoBufferAsync(4096,cancellation);return await response.Content.ReadFromJsonAsync<EnrollmentStatus>(Wire.Json,cancellation);}
    void State(string state){if(lastState==state)return;lastState=state;log.Emit("enrollment_state",state=="approved"?"info":"warning",fields:[("reason",state)]);}
}
