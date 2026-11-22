using DBMonitor.Infrastructure;
using DBMonitor.Licensing;
using Microsoft.AspNetCore.Antiforgery;

namespace DBMonitor.Portal;

public sealed record LicenseUpload(string Token,long Version=0);
public static class LicenseEndpoints
{
    public static void MapLicensing(this WebApplication app,PortalSettings settings)
    {
        app.MapGet("/api/license",(HttpContext ctx)=>{
            var status=settings.LicenseStatus();var admin=ctx.Access().Allows("license.manage");
            return Results.Json(new{status=status.Public(),canManage=admin,details=admin?status.License:null,installationId=admin?status.InstallationId:(Guid?)null});
        }).RequireAuthorization();
        app.MapPost("/api/license/request",async(HttpContext ctx,IAntiforgery csrf,AccessStore access)=>{
            await csrf.ValidateRequestAsync(ctx);var request=settings.Licensing.Request();access.Audit(ctx.Access().User.Id,"license_request_exported",request.InstallationId.ToString());return Results.Json(request);
        }).RequireAuthorization();
        app.MapPost("/api/license/preview",async(HttpContext ctx,IAntiforgery csrf,AccessStore access)=>{
            await csrf.ValidateRequestAsync(ctx);var upload=await ctx.Request.ReadFromJsonAsync<LicenseUpload>()??throw new ArgumentException("请选择授权文件。");
            try {var status=settings.LicenseStatus();var candidate=settings.Licensing.Preview(upload.Token,status.UsedInstances);return Results.Json(new{license=candidate,version=status.Version,usedInstances=status.UsedInstances});}
            catch(LicenseException e){access.Audit(ctx.Access().User.Id,"license_validation_failed","candidate","denied",e.Code);throw;}
        }).RequireAuthorization();
        app.MapPost("/api/license/import",async(HttpContext ctx,IAntiforgery csrf,AccessStore access)=>{
            await csrf.ValidateRequestAsync(ctx);var upload=await ctx.Request.ReadFromJsonAsync<LicenseUpload>()??throw new ArgumentException("请选择授权文件。");
            try{var claims=settings.Licensing.Import(upload.Token,upload.Version,(db,tx)=>settings.Control is null?settings.ActiveTargets.Count(t=>t.Kind=="instance"):ControlStore.LicensedInstanceCount(db,tx),ctx.Access().User.Id);access.Audit(ctx.Access().User.Id,"product_license_imported",claims.LicenseId.ToString());return Results.Ok(new{imported=true});}
            catch(LicenseException e){access.Audit(ctx.Access().User.Id,"license_import_failed","candidate","denied",e.Code);throw;}
        }).RequireAuthorization();
        app.MapGet("/api/license/audit",()=>Results.Json(settings.Licensing.AuditHistory())).RequireAuthorization();
    }
}
