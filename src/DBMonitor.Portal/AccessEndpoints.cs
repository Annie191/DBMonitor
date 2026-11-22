using Microsoft.AspNetCore.Antiforgery;

namespace DBMonitor.Portal;

public sealed record UserChange(string? Id,string Username,string Name,string Email,string Status,AccessBinding[] Bindings,long Version=0);
public sealed record RoleChange(string? Id,string Name,string Type,string[] Permissions,long Version=0);
public sealed record CredentialChange(string Password,string? CurrentPassword=null,string? Code=null);
public sealed record ActivationChange(string Token,string Password);
public sealed record PermissionPreview(string UserId,string TargetId);
public static class AccessEndpoints
{
    public static void UseAccess(this WebApplication app)
    {
        app.Use(async(ctx,next)=>{
            if(!ctx.Request.Path.StartsWithSegments("/api")){await next();return;}
            var path=ctx.Request.Path.Value!.TrimEnd('/');var method=ctx.Request.Method;
            if(path is "/api/session" or "/api/login" or "/api/activate"){await next();return;}
            if(ctx.User.Identity?.IsAuthenticated!=true){ctx.Response.StatusCode=401;return;}
            var access=ctx.Access();
            bool allowed=path switch {
                "/api/logout"=>method=="POST",
                "/api/me" or "/api/me/sessions"=>method=="GET",
                "/api/license"=>method=="GET",
                "/api/license/request" or "/api/license/preview" or "/api/license/import"=>method=="POST"&&access.Allows("license.manage"),
                "/api/license/audit"=>method=="GET"&&access.Allows("license.manage"),
                "/api/me/password" or "/api/me/revoke-sessions" or "/api/me/mfa/setup" or "/api/me/mfa/confirm" or "/api/me/mfa/disable"=>method=="POST",
                "/api/access"=>method=="GET"&&access.Allows("access.read"),
                "/api/access/audit"=>method=="GET"&&access.Allows("audit.read"),
                "/api/access/evaluate"=>method=="POST"&&access.Allows("access.read"),
                "/api/access/users" or "/api/access/roles"=>method=="POST"&&access.Allows("access.manage"),
                "/api/snapshot"=>method=="GET"&&access.Any("monitor.read"),
                "/api/history"=>method=="GET"&&access.Any("monitor.read"),
                "/api/backups" or "/api/backups/history"=>method=="GET"&&access.Any("monitor.read"),
                "/api/backups/policy"=>method=="POST"&&access.Allows("alerts.rules.manage"),
                "/api/alerts" or "/api/alerts/overview"=>method=="GET"&&access.Any("alerts.read"),
                "/api/alerts/rules"=>method=="GET"?(access.Any("alerts.read")||access.Allows("alerts.rules.manage")):method=="POST"&&access.Allows("alerts.rules.manage"),
                "/api/alerts/channels"=>access.Allows("notifications.manage")&&method is "GET" or "POST",
                "/api/alerts/mail-status"=>method=="GET"&&access.Allows("notifications.manage"),
                "/api/alerts/mail-channels"=>method=="POST"&&access.Allows("notifications.manage"),
                "/api/alerts/deliveries"=>method=="GET"&&access.Allows("notifications.manage"),
                "/api/management"=>method=="GET"&&(access.Allows("agents.read")||access.Allows("monitor.manage")),
                "/api/management/collectors"=>method=="POST"&&access.Allows("agents.manage"),
                "/api/management/targets"=>method=="POST"&&access.Allows("monitor.manage"),
                "/api/diagnostics"=>method=="GET"&&(access.Allows("diagnostics.platform.read")||access.Any("diagnostics.target.read")),
                _=>Specific(path,method,access)
            };
            if(!allowed){ctx.RequestServices.GetRequiredService<AccessStore>().Audit(access.User.Id,"access_denied",path[..Math.Min(path.Length,180)],"denied",method);ctx.Response.StatusCode=403;await ctx.Response.WriteAsJsonAsync(new{error="没有执行此操作的权限。"});return;}
            await next();
            if(method=="POST"&&ctx.Response.StatusCode is >=200 and <300&&(path.StartsWith("/api/management/",StringComparison.Ordinal)||path.StartsWith("/api/alerts/",StringComparison.Ordinal)))ctx.RequestServices.GetRequiredService<AccessStore>().Audit(access.User.Id,path.StartsWith("/api/management/",StringComparison.Ordinal)?"management_change":"alert_change",path);
        });
    }
    static bool Specific(string path,string method,AccessContext access)
    {
        var parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length==5&&parts[1]=="access"&&parts[2]=="users"&&Guid.TryParse(parts[3],out _)&&parts[4] is "activation" or "revoke-sessions")return method=="POST"&&access.Allows("access.manage");
        if(parts.Length==4&&parts[1]=="alerts"&&Guid.TryParse(parts[2],out _)&&parts[3] is "diagnosis" or "diagnosis-export")return method=="GET"&&access.Any("monitor.context.read");
        if(parts.Length==3&&parts[1]=="alerts"&&Guid.TryParse(parts[2],out _))return method=="GET"&&access.Any("alerts.read");
        if(parts.Length==4&&parts[1]=="alerts"&&Guid.TryParse(parts[2],out _)&&parts[3]=="ack")return method=="POST"&&access.Any("alerts.ack");
        if(parts.Length==5&&parts[1]=="alerts"&&parts[2]=="channels"&&parts[4] is "test" or "probe")return method=="POST"&&access.Allows("notifications.test");
        if(parts.Length==5&&parts[1]=="alerts"&&parts[2]=="channels"&&parts[4]=="delete")return method=="POST"&&access.Allows("notifications.manage");
        if(parts.Length==4&&parts[1]=="management"&&parts[2]=="download")return method=="GET"&&access.Allows("agents.package.download");
        if(parts.Length==5&&parts[1]=="management"&&parts[2]=="collectors"&&parts[4]=="delete")return method=="POST"&&access.Allows("agents.manage");
        if(path=="/api/management/enrollment-codes"||parts.Length==5&&parts[1]=="management"&&parts[2]=="enrollment-codes"&&parts[4] is "revoke" or "delete")return method=="POST"&&access.Allows("agents.credentials.manage");
        if(parts.Length==5&&parts[1]=="management"&&parts[2]=="enrollments"&&parts[4] is "approve" or "reject")return method=="POST"&&access.Allows("agents.approve");
        return false;
    }
    public static void MapAccess(this WebApplication app)
    {
        var group=app.MapGroup("/api/access").RequireAuthorization();
        group.MapGet("",(AccessStore store)=>Results.Json(store.Directory()));
        group.MapGet("/audit",(DateTimeOffset? from,DateTimeOffset? to,string? search,string? result,int? page,AccessStore store)=>Results.Json(store.AuditSearch(from??DateTimeOffset.UtcNow.AddMonths(-1),to??DateTimeOffset.UtcNow.AddSeconds(1),search,result,page??1)));
        group.MapPost("/users",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<UserChange>()??throw new ArgumentException("缺少用户信息。");return Results.Json(store.SaveUser(c.Id,c.Username,c.Name,c.Email,c.Status,c.Bindings,c.Version,ctx.Access().User.Id));});
        group.MapPost("/roles",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<RoleChange>()??throw new ArgumentException("缺少角色信息。");return Results.Json(store.SaveRole(c.Id,c.Name,c.Type,c.Permissions,c.Version,ctx.Access().User.Id));});
        group.MapPost("/evaluate",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{
            await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<PermissionPreview>()??throw new ArgumentException("缺少预览对象。");var access=store.Evaluate(c.UserId);
            if(!access.Targets.Any(t=>t.Id==c.TargetId))return Results.NotFound();
            return Results.Json(new{user=access.User,targetId=c.TargetId,results=AccessCatalog.Permissions.Select(p=>new{permission=p.Id,allowed=access.Allows(p.Id,c.TargetId)})});
        });
        group.MapPost("/users/{id:guid}/activation",async(Guid id,HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);return Results.Json(store.Activation(id.ToString(),ctx.Access().User.Id));});
        group.MapPost("/users/{id:guid}/revoke-sessions",async(Guid id,HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);store.RevokeSessions(id.ToString(),ctx.Access().User.Id);return Results.Ok();});
        app.MapPost("/api/activate",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{
            await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<ActivationChange>();if(c?.Token is null||c.Password is null)return Results.BadRequest();
            return store.Activate(c.Token,c.Password)?Results.Ok(new{activated=true}):Results.BadRequest(new{error="链接无效、已使用或已过期。"});
        }).RequireRateLimiting("credentials");
        var me=app.MapGroup("/api/me").RequireAuthorization();
        me.MapGet("",(HttpContext ctx)=>Results.Json(new{user=ctx.Access().User,permissions=ctx.Access().Permissions,provider="local",sso="reserved"}));
        me.MapGet("/sessions",(HttpContext ctx,AccessStore store)=>Results.Json(store.Sessions(ctx.Access().User.Id,ctx.User.SessionId())));
        me.MapPost("/revoke-sessions",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);store.RevokeSessions(ctx.Access().User.Id,ctx.Access().User.Id,ctx.User.SessionId());return Results.Ok();});
        me.MapPost("/password",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<CredentialChange>()??throw new ArgumentException("缺少密码信息。");return store.ChangePassword(ctx.Access().User.Id,c.CurrentPassword??"",c.Password,c.Code)?Results.Ok():Results.BadRequest(new{error="身份验证失败。"});}).RequireRateLimiting("credentials");
        me.MapPost("/mfa/setup",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<CredentialChange>()??throw new ArgumentException("缺少验证信息。");return Results.Json(store.BeginMfa(ctx.Access().User.Id,c.Password));}).RequireRateLimiting("credentials");
        me.MapPost("/mfa/confirm",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<CredentialChange>()??throw new ArgumentException("缺少验证码。");return Results.Json(store.ConfirmMfa(ctx.Access().User.Id,c.Code??""));}).RequireRateLimiting("credentials");
        me.MapPost("/mfa/disable",async(HttpContext ctx,IAntiforgery csrf,AccessStore store)=>{await csrf.ValidateRequestAsync(ctx);var c=await ctx.Request.ReadFromJsonAsync<CredentialChange>()??throw new ArgumentException("缺少验证信息。");return store.DisableMfa(ctx.Access().User.Id,c.Password,c.Code??"")?Results.Ok():Results.BadRequest(new{error="身份验证失败。"});}).RequireRateLimiting("credentials");
    }
}
