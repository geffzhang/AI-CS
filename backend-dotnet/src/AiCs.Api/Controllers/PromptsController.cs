using System.Text.Json.Serialization;
using AiCs.Api.Authorization;
using AiCs.Application.Prompts;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class PromptsController(
    IPromptSettingsCommandService commands,
    IPromptSettingsQueries queries,
    AgentPermissionSupport permissions) : ControllerBase
{
    [HttpGet("agent/prompts")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "prompts", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        var userId = Request.Query["user_id"].FirstOrDefault();
        if (!ApiControllerSupport.TryParseUnsignedRouteId(userId, out _))
        {
            return ApiControllerSupport.Error(this, 400, "user_id 不合法");
        }

        var result = await queries.ListAsync(cancellationToken);
        return result.IsSuccess
            ? Ok(new { Prompts = result.Value })
            : ApiControllerSupport.Error(this, 500, result.Error.Message);
    }

    [HttpPut("agent/prompts")]
    [AdminAccessPermission("prompts")]
    [ServiceFilter(typeof(AdminAccessFilter))]
    public async Task<IActionResult> Update(CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "prompts", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new UpdateBody());
        if (body.Value is not { UserId: > 0, Key: { Length: > 0 } } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        var result = await commands.UpdateAsync(
            input.UserId,
            input.UserId,
            input.Key,
            input.Content ?? string.Empty,
            cancellationToken);
        if (result.IsSuccess)
        {
            return Ok(new { Message = "保存成功" });
        }

        return result.Error.Code switch
        {
            "user.not_found" => ApiControllerSupport.Error(this, 400, "用户不存在"),
            "prompt_setting.forbidden" =>
                ApiControllerSupport.Error(this, 400, "仅管理员可修改提示词配置"),
            "prompt_setting.value_invalid" =>
                ApiControllerSupport.Error(this, 400, "不支持的提示词 key"),
            _ => ApiControllerSupport.Error(this, 400, result.Error.Message)
        };
    }

    private sealed record UpdateBody(
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] long UserId = 0,
        string? Key = null,
        string? Content = null);
}
