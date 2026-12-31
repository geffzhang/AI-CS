using System.Text.Json.Serialization;
using AiCs.Api.Authorization;
using AiCs.Application.AiConfigurations;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class AiConfigurationController(
    IAiConfigurationCommandService commands,
    IAiConfigurationQueries queries,
    AgentPermissionSupport permissions) : ControllerBase
{
    [HttpPost("agent/ai-config/{userId}")]
    public async Task<IActionResult> Create(string userId, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "settings", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseUnsignedLong(userId, out var ownerId))
        {
            return ApiControllerSupport.Error(this, 400, "user_id 不合法");
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new CreateBody());
        if (body.Value is not
            {
                Provider: { Length: > 0 },
                ApiUrl: { Length: > 0 },
                ApiKey: { Length: > 0 },
                Model: { Length: > 0 }
            } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        var created = await commands.CreateAsync(
            actor.Value!.AgentId,
            ownerId,
            new AiConfigurationWrite(
                input.Provider,
                input.ApiUrl,
                input.ApiKey,
                input.Model,
                input.ModelType,
                input.IsActive,
                input.IsPublic,
                input.Description),
            cancellationToken);
        if (created.IsSuccess)
        {
            return Ok(created.Value);
        }

        return created.Error.Code switch
        {
            "user.not_found" => ApiControllerSupport.Error(this, 500, "用户不存在"),
            "ai_configuration.api_key.required" => ApiControllerSupport.Error(this, 400, "请求参数错误"),
            _ => ApiControllerSupport.Error(this, 500, created.Error.Message)
        };
    }

    [HttpGet("agent/ai-config/{userId}")]
    public async Task<IActionResult> List(string userId, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "settings", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseUnsignedLong(userId, out var ownerId))
        {
            return ApiControllerSupport.Error(this, 400, "user_id 不合法");
        }

        var result = await queries.ListAsync(ownerId, cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : ApiControllerSupport.Error(this, 500, "查询失败");
    }

    [HttpGet("agent/ai-config/{userId}/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "settings", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseUnsignedLong(id, out var configurationId))
        {
            return ApiControllerSupport.Error(this, 400, "id 不合法");
        }

        var result = await queries.FindByIdAsync(configurationId, cancellationToken);
        return result.IsSuccess && result.Value is not null
            ? Ok(result.Value)
            : ApiControllerSupport.Error(this, 404, "AI 配置不存在");
    }

    [HttpPut("agent/ai-config/{userId}/{id}")]
    public async Task<IActionResult> Update(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "settings", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseUnsignedLong(id, out var configurationId))
        {
            return ApiControllerSupport.Error(this, 400, "id 不合法");
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new UpdateBody());
        if (body.Value is not { } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        var current = await queries.FindByIdAsync(configurationId, cancellationToken);
        if (current.IsFailure)
        {
            return ApiControllerSupport.Error(this, 500, current.Error.Message);
        }

        if (current.Value is null)
        {
            return ApiControllerSupport.Error(this, 500, "AI 配置不存在");
        }

        var updated = await commands.UpdateAsync(
            actor.Value!.AgentId,
            current.Value.UserId,
            configurationId,
            new AiConfigurationWrite(
                input.Provider,
                input.ApiUrl,
                input.ApiKey,
                input.Model,
                input.ModelType,
                input.IsActive,
                input.IsPublic,
                input.Description),
            cancellationToken);
        if (updated.IsSuccess)
        {
            return Ok(updated.Value);
        }

        return updated.Error.Code switch
        {
            "ai_configuration.api_key.required" =>
                ApiControllerSupport.Error(this, 500, "API Key 不能为空"),
            "ai_configuration.not_found" =>
                ApiControllerSupport.Error(this, 500, "AI 配置不存在"),
            _ => ApiControllerSupport.Error(this, 500, updated.Error.Message)
        };
    }

    [HttpDelete("agent/ai-config/{userId}/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "settings", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseUnsignedLong(id, out var configurationId))
        {
            return ApiControllerSupport.Error(this, 400, "id 不合法");
        }

        var current = await queries.FindByIdAsync(configurationId, cancellationToken);
        if (current.IsFailure)
        {
            return ApiControllerSupport.Error(this, 500, "删除失败");
        }

        if (current.Value is not null)
        {
            var deleted = await commands.DeleteAsync(
                actor.Value!.AgentId,
                current.Value.UserId,
                configurationId,
                cancellationToken);
            if (deleted.IsFailure)
            {
                return ApiControllerSupport.Error(this, 500, "删除失败");
            }
        }

        return Ok(new { Message = "删除成功" });
    }

    private static bool TryParseUnsignedLong(string text, out long value)
    {
        value = 0;
        if (!ApiControllerSupport.TryParseUnsignedRouteId(text, out var unsigned)
            || unsigned > long.MaxValue)
        {
            return false;
        }

        value = (long)unsigned;
        return true;
    }

    private sealed record CreateBody(
        string? Provider = null,
        string? ApiUrl = null,
        string? ApiKey = null,
        string? Model = null,
        string? ModelType = null,
        bool IsActive = false,
        bool IsPublic = false,
        string? Description = null);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    private sealed record UpdateBody(
        string? Provider = null,
        string? ApiUrl = null,
        string? ApiKey = null,
        string? Model = null,
        string? ModelType = null,
        bool? IsActive = null,
        bool? IsPublic = null,
        string? Description = null);
}
