using System.Security.Claims;

namespace DBMonitor.Portal;

public sealed record AccessPermission(string Id,string Name,string Type,string Description,bool Sensitive=false);
public sealed record AccessRole(string Id,string Name,string Type,bool BuiltIn,string[] Permissions,long Version=1);
public sealed record AccessBinding(string Role,string Scope,string[] Members);
public sealed record AccessUser(string Id,string Username,string Name,string Email,string Status,bool Mfa,string? LastLogin,long Version,AccessBinding[] Bindings,bool Activated);
public sealed record AccessEnvironment(string Id,string Name);
public sealed record AccessTarget(string Id,string Name,string EnvironmentId,bool Enabled);
public sealed record AccessContext(AccessUser User,AccessRole[] Roles,AccessTarget[] Targets)
{
    public bool Allows(string permission,string? target=null) => User.Status=="active" && User.Bindings.Any(binding => {
        var role=Roles.FirstOrDefault(r=>r.Id==binding.Role);
        if(role is null||!role.Permissions.Contains(permission))return false;
        if(AccessCatalog.Permissions.FirstOrDefault(p=>p.Id==permission)?.Type=="platform")return role.Type=="platform"&&binding.Scope=="all";
        if(binding.Scope=="all")return true;
        var resource=Targets.FirstOrDefault(t=>t.Id==target);
        return resource is not null&&(binding.Scope=="target"&&binding.Members.Contains(resource.Id)||binding.Scope=="environment"&&binding.Members.Contains(resource.EnvironmentId));
    });
    public bool Any(string permission)=>Allows(permission)||Targets.Any(t=>Allows(permission,t.Id));
    public string[] AllowedTargets(string permission)=>Targets.Where(t=>Allows(permission,t.Id)).Select(t=>t.Id).ToArray();
    public string[] Permissions=>AccessCatalog.Permissions.Where(p=>Any(p.Id)).Select(p=>p.Id).ToArray();
}
public static class AccessCatalog
{
    public static readonly AccessPermission[] Permissions=[
        new("monitor.read","查看监控与拓扑","resource","查看实例、数据库和性能曲线"),
        new("alerts.read","查看告警历史","resource","查看授权实例的普通告警"),
        new("monitor.context.read","查看 SQL 与客户端诊断","resource","SQL、客户端、登录用户和死锁详情",true),
        new("alerts.ack","确认告警","resource","记录处理人员和确认时间"),
        new("diagnostics.target.read","查看对象诊断日志","resource","仅查看所授权实例的日志"),
        new("monitor.manage","配置监控接入","platform","实例、环境、端点与采集器绑定"),
        new("agents.read","查看 Agent","platform","采集器、心跳与接入申请"),
        new("agents.manage","管理 Agent","platform","启用、停用、修改配置及删除未绑定的代理"),
        new("agents.approve","审批 Agent","platform","批准或拒绝接入申请"),
        new("agents.credentials.manage","管理接入凭据","platform","接入码及 Agent 令牌",true),
        new("agents.package.download","下载安装包","platform","下载 Agent 发布包"),
        new("alerts.rules.manage","配置告警规则","platform","修改全局阈值与启用状态"),
        new("notifications.manage","配置通知通道","platform","邮件、短信与收件人"),
        new("notifications.test","发送通知测试","platform","发送邮件或短信测试"),
        new("diagnostics.platform.read","查看平台日志","platform","全平台服务与 Agent 日志"),
        new("access.read","查看用户与授权","platform","用户、角色、范围与权限预览"),
        new("access.manage","管理用户与授权","platform","包含授予全平台权限的能力",true),
        new("license.manage","管理产品授权","platform","管理员导出部署申请、校验及导入离线授权",true),
        new("audit.read","查看安全审计","platform","查询登录、授权及敏感访问记录")
    ];
    public static readonly Dictionary<string,string[]> Dependencies=new(){
        ["monitor.context.read"]=["monitor.read","alerts.read"],["alerts.ack"]=["alerts.read"],["diagnostics.target.read"]=["monitor.read"],
        ["agents.manage"]=["agents.read"],["agents.approve"]=["agents.read"],["agents.credentials.manage"]=["agents.read"],
        ["notifications.test"]=["notifications.manage"],["access.manage"]=["access.read"]
    };
    public static AccessRole[] Defaults()=>[
        new("super","超级管理员","platform",true,Permissions.Select(p=>p.Id).ToArray()),
        new("monitor-admin","监控管理员","platform",true,Permissions.Where(p=>p.Id is not ("monitor.context.read" or "access.read" or "access.manage" or "audit.read" or "license.manage")).Select(p=>p.Id).ToArray()),
        new("dba","DBA","resource",true,Permissions.Where(p=>p.Type=="resource").Select(p=>p.Id).ToArray()),
        new("operator","值班运维","resource",true,["monitor.read","alerts.read","alerts.ack","diagnostics.target.read"]),
        new("reader","只读用户","resource",true,["monitor.read","alerts.read"]),
        new("auditor","审计员","platform",true,["access.read","audit.read"])
    ];
    public static AccessContext Access(this HttpContext context)=>(AccessContext)context.Items[typeof(AccessContext)]!;
    public static string SessionId(this ClaimsPrincipal user)=>user.FindFirstValue("session")??"";
}
public sealed class AccessConflictException(string message):Exception(message);
