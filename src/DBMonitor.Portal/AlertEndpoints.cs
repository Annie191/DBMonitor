using Microsoft.AspNetCore.Antiforgery;

namespace DBMonitor.Portal;

public static partial class AlertEndpoints
{
    public static void MapAlerts(this WebApplication app)
    {
        var group = app.MapGroup("/api/alerts").RequireAuthorization();
        group.MapGet("/overview", (HttpContext ctx,AlertStore store) => Results.Json(store.Overview(ctx.Access().Allows("alerts.read")?null:ctx.Access().AllowedTargets("alerts.read"))));
        MapMailConfiguration(group);
        group.MapGet("/channels", (AlertStore store) => Results.Json(store.Channels()));
        group.MapGet("/rules", (HttpContext ctx,AlertStore store) => Results.Json(ctx.Access().Allows("alerts.rules.manage")?(object)store.Rules():store.Rules().Select(r=>new{r.Id,r.Name})));
        group.MapGet("", (HttpContext ctx,DateTimeOffset? from, DateTimeOffset? to, string? status, string? severity, string? target, string? rule, string? search, int? page, AlertStore store) =>
            !string.IsNullOrEmpty(target)&&!ctx.Access().Allows("alerts.read",target)?Results.NotFound():Results.Json(store.Search(from ?? DateTimeOffset.UtcNow.AddMonths(-1), to ?? DateTimeOffset.UtcNow.AddSeconds(1), status, severity, target, rule, search, page ?? 1,ctx.Access().Allows("alerts.read")?null:ctx.Access().AllowedTargets("alerts.read"))));
        group.MapGet("/deliveries", (int? page, AlertStore store) => Results.Json(store.Deliveries(page ?? 1)));
        group.MapGet("/{id:guid}", (Guid id,HttpContext ctx, AlertStore store,AccessStore accessStore) => {
            var target=store.TargetOf(id.ToString());if(target is null||!ctx.Access().Allows("alerts.read",target))return Results.NotFound();
            var sensitive=ctx.Access().Allows("monitor.context.read",target);
            if(sensitive)accessStore.Audit(ctx.Access().User.Id,"alert_context_read",id.ToString());
            return Results.Json(store.Detail(id.ToString(),sensitive,ctx.Access().Allows("notifications.manage")));
        });
        foreach(var route in new[]{"diagnosis","diagnosis-export"})
        {
            var export=route=="diagnosis-export";
            group.MapGet("/{id:guid}/"+route,(Guid id,HttpContext ctx,AlertStore store,IncidentDiagnostics diagnostics,AccessStore accessStore)=>{
                var target=store.TargetOf(id.ToString());if(target is null||!ctx.Access().Allows("alerts.read",target))return Results.NotFound();
                if(!ctx.Access().Allows("monitor.context.read",target))return Results.StatusCode(403);
                var result=diagnostics.Read(id.ToString());
                accessStore.Audit(ctx.Access().User.Id,export?"incident_diagnosis_export":"incident_diagnosis_read",id.ToString());
                return export?Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result,DBMonitor.Contracts.Wire.Json),"application/json",$"diagnosis-{id}.json"):Results.Json(result);
            });
        }
        group.MapPost("/channels", async (HttpContext context, IAntiforgery csrf, AlertStore store) =>
        {
            await csrf.ValidateRequestAsync(context); var channel = await context.Request.ReadFromJsonAsync<ChannelSettings>();
            if (channel is null) return Results.BadRequest(); channel.Validate(false); store.SaveChannel(channel, context.User.Identity!.Name!); return Results.Json(new { saved = true });
        });
        group.MapPost("/rules", async (HttpContext context, IAntiforgery csrf, AlertStore store) =>
        {
            await csrf.ValidateRequestAsync(context); var rules = await context.Request.ReadFromJsonAsync<List<AlertRule>>();
            if (rules is null || rules.Any(r => r is null)) return Results.BadRequest(); store.SaveRules(rules, context.User.Identity!.Name!); return Results.Json(new { saved = true });
        });
        group.MapPost("/channels/{id}/test", async (string id, HttpContext context, IAntiforgery csrf, AlertStore store) =>
        {
            await csrf.ValidateRequestAsync(context); var count = store.QueueTest(id, context.User.Identity!.Name!); return Results.Json(new { queued = count });
        }).RequireRateLimiting("notification-test");
        group.MapPost("/{id:guid}/ack", async (Guid id, HttpContext context, IAntiforgery csrf, AlertStore store) =>
        {
            await csrf.ValidateRequestAsync(context);var target=store.TargetOf(id.ToString());if(target is null||!context.Access().Allows("alerts.ack",target))return Results.NotFound();store.Acknowledge(id.ToString(), context.User.Identity!.Name!); return Results.Json(new { acknowledged = true });
        });
    }
}
