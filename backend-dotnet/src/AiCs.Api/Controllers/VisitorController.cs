using AiCs.Api.Realtime;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class VisitorController(
    ConversationWebSocketHub hub,
    IUserQueries users,
    ILogger<VisitorController> logger) : ControllerBase
{
    [HttpGet("visitor/online-agents")]
    public async Task<IActionResult> OnlineAgents(CancellationToken cancellationToken)
    {
        var onlineAgentIds = hub.GetOnlineAgentIds().ToHashSet();
        if (onlineAgentIds.Count == 0)
        {
            return Ok(new { agents = Array.Empty<OnlineAgent>() });
        }

        var result = await users.ListAsync(cancellationToken);
        if (result.IsFailure)
        {
            logger.LogError("Could not list locally connected agents: {ErrorCode}", result.Error.Code);
            return ApiControllerSupport.Error(this, StatusCodes.Status500InternalServerError, "获取在线客服列表失败");
        }

        var agents = result.Value
            .Where(user => onlineAgentIds.Contains(user.Id) && user.Role is "admin" or "agent")
            .Select(user => new OnlineAgent(user.Id, user.Nickname, user.AvatarUrl))
            .ToArray();
        return Ok(new { agents });
    }

    private sealed record OnlineAgent(long Id, string Nickname, string AvatarUrl);
}
