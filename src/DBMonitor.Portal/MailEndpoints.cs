using Microsoft.AspNetCore.Antiforgery;

namespace DBMonitor.Portal;

public static partial class AlertEndpoints
{
    static void MapMailConfiguration(RouteGroupBuilder group)
    {
        group.MapGet("/mail-status",(AlertStore store)=>Results.Json(store.MailStatus()));
        group.MapPost("/mail-channels",async(HttpContext ctx,IAntiforgery csrf,AlertStore store)=>{
            await csrf.ValidateRequestAsync(ctx);return Results.Json(store.CreateMailChannel(ctx.Access().User.Id));
        });
        group.MapPost("/channels/{id}/delete",async(string id,MailVersion change,HttpContext ctx,IAntiforgery csrf,AlertStore store)=>{
            await csrf.ValidateRequestAsync(ctx);store.DeleteMailChannel(id,change.Version,ctx.Access().User.Id);return Results.Ok();
        });
        group.MapPost("/channels/{id}/probe",async(string id,HttpContext ctx,IAntiforgery csrf,AlertStore store,NotificationTransport transport)=>{
            await csrf.ValidateRequestAsync(ctx);
            var channel=store.Channels(true).SingleOrDefault(c=>c.Id==id)??throw new ArgumentException("未知邮件配置。");
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var report=await transport.Probe(channel,timeout.Token);store.SaveMailProbe(report,ctx.Access().User.Id);return Results.Json(report);
        }).RequireRateLimiting("notification-test");
    }
}
public sealed record MailVersion(long Version);
