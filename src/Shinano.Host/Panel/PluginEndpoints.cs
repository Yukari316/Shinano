using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;
using Shinano.Host.Plugins;

namespace Shinano.Host.Panel;

/// <summary>插件管理：状态、启停、顺序、配置表单、机密表单与专有面板的页面资源。</summary>
internal static class PluginEndpoints
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>全部插件的状态快照。</summary>
    internal static Task<IReadOnlyList<PluginSnapshot>> ListAsync(PluginRuntime plugins, CancellationToken cancellationToken) =>
        plugins.SnapshotAsync(cancellationToken);

    internal static async Task<IResult> EnableAsync(string id, PluginRuntime plugins, CancellationToken cancellationToken) =>
        await plugins.EnableAsync(id, cancellationToken) is { } error
            ? PanelResults.Error(StatusCodes.Status409Conflict, error)
            : Results.NoContent();

    internal static async Task<IResult> DisableAsync(string id, PluginRuntime plugins, CancellationToken cancellationToken) =>
        await plugins.DisableAsync(id, cancellationToken) is { } error
            ? PanelResults.Error(StatusCodes.Status409Conflict, error)
            : Results.NoContent();

    internal static async Task<IResult> OrderAsync(string?[] ids, PluginRuntime plugins, CancellationToken cancellationToken)
    {
        // 面板总是发送去重后的完整列表；重复会让同一插件在事件链中出现两次，直接拒绝。
        string[] valid = [.. ids.OfType<string>()];
        if (valid.Length != ids.Length || valid.Distinct(StringComparer.Ordinal).Count() != valid.Length)
            return PanelResults.Error(StatusCodes.Status400BadRequest, "插件顺序中的 ID 不能为空或重复");

        return await plugins.SetOrderAsync(valid, cancellationToken) is { } error
            ? PanelResults.Error(StatusCodes.Status409Conflict, error)
            : Results.NoContent();
    }

    internal static async Task<IResult> GetConfigAsync(string id, PluginRuntime plugins, CancellationToken cancellationToken) =>
        await plugins.GetConfigAsync(id, cancellationToken) is { } view
            ? Results.Ok(view)
            : PanelResults.Error(StatusCodes.Status404NotFound, "插件不存在或没有配置表单");

    internal static async Task<IResult> SaveConfigAsync(
        string            id,
        JsonNode?         config,
        PluginRuntime     plugins,
        CancellationToken cancellationToken) =>
        await plugins.SaveConfigAsync(id, config, cancellationToken) switch
        {
            null                     => PanelResults.Error(StatusCodes.Status404NotFound, "插件不存在或没有配置表单"),
            { Count: 0 }             => Results.NoContent(),
            IReadOnlyList<string> errors => Results.Json(new { message = "配置无效", errors }, statusCode: StatusCodes.Status400BadRequest)
        };

    internal static async Task<IResult> GetSecretsAsync(string id, PluginRuntime plugins, CancellationToken cancellationToken)
    {
        try
        {
            return await plugins.GetSecretsAsync(id, cancellationToken) is { } fields
                ? Results.Ok(fields)
                : PanelResults.Error(StatusCodes.Status404NotFound, "插件不存在或没有机密");
        }
        catch (JsonException)
        {
            return SecretsFileInvalid(id);
        }
    }

    internal static async Task<IResult> SaveSecretsAsync(
        string            id,
        JsonObject        changes,
        PluginRuntime     plugins,
        CancellationToken cancellationToken)
    {
        try
        {
            return await plugins.SaveSecretsAsync(id, changes, cancellationToken) switch
            {
                null                         => PanelResults.Error(StatusCodes.Status404NotFound, "插件不存在或没有机密"),
                { Count: 0 }                 => Results.NoContent(),
                IReadOnlyList<string> errors => Results.Json(new { message = "机密无效", errors }, statusCode: StatusCodes.Status400BadRequest)
            };
        }
        catch (JsonException)
        {
            return SecretsFileInvalid(id);
        }
    }

    private static IResult SecretsFileInvalid(string id) =>
        PanelResults.Error(StatusCodes.Status409Conflict, $"机密文件 secrets/{id}.json 的内容与插件的机密类型不兼容，请检查或删除该文件");

    // 只在插件启用且登记了页面时提供 web/ 下的文件，路径不能越出 web/。
    // 插件入口文件名不带内容哈希，要求浏览器每次按最后修改时间与实体标签向服务端验证，避免重编、升级或降级回滚后沿用旧缓存。
    internal static IResult ServeWebFile(string id, string path, PluginRuntime plugins, HttpContext context)
    {
        if (plugins.FindActivePage(id)?.ResolveWebFile(path) is not { } file) return Results.NotFound();

        context.Response.Headers.CacheControl = "no-cache";
        string contentType = ContentTypes.TryGetContentType(file, out string? type) ? type : "application/octet-stream";
        FileInfo info = new(file);
        DateTime writeUtc = info.LastWriteTimeUtc;
        long wholeSecondTicks = writeUtc.Ticks - (writeUtc.Ticks % TimeSpan.TicksPerSecond);
        DateTimeOffset lastModified = new(wholeSecondTicks, TimeSpan.Zero);
        EntityTagHeaderValue entityTag = new(
            string.Create(CultureInfo.InvariantCulture, $"\"{writeUtc.Ticks:x}-{info.Length:x}\""));
        return Results.File(file, contentType, lastModified: lastModified, entityTag: entityTag);
    }
}
