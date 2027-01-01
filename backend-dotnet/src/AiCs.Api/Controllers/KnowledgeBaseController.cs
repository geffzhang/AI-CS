using AiCs.Api.Authorization;
using AiCs.Application.KnowledgeBases;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class KnowledgeBaseController(
    IKnowledgeBaseCommandService commands,
    IKnowledgeBaseQueries queries,
    AgentPermissionSupport permissions) : ControllerBase
{
    [HttpGet("knowledge-bases")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        var result = await queries.ListAsync(cancellationToken);
        return result.IsSuccess
            ? Ok(new { KnowledgeBases = result.Value })
            : ApiControllerSupport.Error(this, 500, "获取知识库列表失败");
    }

    [HttpGet("knowledge-bases/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseId(id, out var parsedId))
        {
            return InvalidId();
        }

        if (parsedId > long.MaxValue)
        {
            return ApiControllerSupport.Error(this, 404, "record not found");
        }

        var result = await queries.FindByIdAsync((long)parsedId, cancellationToken);
        if (result.IsFailure)
        {
            return ApiControllerSupport.Error(this, 404, result.Error.Message);
        }

        return result.Value is null
            ? ApiControllerSupport.Error(this, 404, "record not found")
            : Ok(result.Value);
    }

    [HttpPost("knowledge-bases")]
    public async Task<IActionResult> Create(CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new CreateBody());
        if (!body.IsValid)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        if (body.Value is not { Name: { Length: > 0 } } input)
        {
            return ApiControllerSupport.Error(
                this,
                400,
                "Key: 'Name' Error:Field validation for 'Name' failed on the 'required' tag");
        }

        var result = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest(input.Name, input.Description),
            cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : ApiControllerSupport.Error(this, 500, CreateCommandError(result.Error.Code, result.Error.Message));
    }

    [HttpPut("knowledge-bases/{id}")]
    public async Task<IActionResult> Update(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseId(id, out var parsedId))
        {
            return InvalidId();
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new UpdateBody());
        if (body.Value is not { } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        if (parsedId > long.MaxValue)
        {
            return ApiControllerSupport.Error(this, 500, "record not found");
        }

        var result = await commands.UpdateAsync(
            (long)parsedId,
            new KnowledgeBaseUpdateRequest(input.Name, input.Description, input.RagEnabled),
            cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : ApiControllerSupport.Error(
                this,
                500,
                UpdateCommandError(result.Error.Code, result.Error.Message));
    }

    [HttpPatch("knowledge-bases/{id}/rag-enabled")]
    public async Task<IActionResult> UpdateRagEnabled(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseId(id, out var parsedId))
        {
            return InvalidId();
        }

        var body = await ApiControllerSupport.ReadJsonAsync(
            Request,
            cancellationToken,
            static () => new RagEnabledBody());
        if (body.Value is not { } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        if (parsedId > long.MaxValue)
        {
            return ApiControllerSupport.Error(this, 500, "record not found");
        }

        var result = await commands.UpdateAsync(
            (long)parsedId,
            new KnowledgeBaseUpdateRequest(null, null, input.RagEnabled ?? false),
            cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : ApiControllerSupport.Error(
                this,
                500,
                UpdateCommandError(result.Error.Code, result.Error.Message));
    }

    [HttpDelete("knowledge-bases/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAsync(User, "knowledge", cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        if (!TryParseId(id, out var parsedId))
        {
            return InvalidId();
        }

        if (parsedId > long.MaxValue)
        {
            return Ok(new { Message = "删除成功" });
        }

        var result = await commands.DeleteAsync((long)parsedId, cancellationToken);
        return result.IsSuccess
            ? Ok(new { Message = "删除成功" })
            : ApiControllerSupport.Error(
                this,
                500,
                DeleteCommandError(result.Error.Code, result.Error.Message));
    }

    [HttpGet("knowledge-bases/{id}/documents")]
    public async Task<IActionResult> ListDocuments(string id, CancellationToken cancellationToken)
    {
        var actor = await permissions.RequireAuthenticatedAsync(User, cancellationToken);
        if (actor.Result is not null)
        {
            return actor.Result;
        }

        return Ok(new { Message = "请使用 /documents?knowledge_base_id=:id" });
    }

    private IActionResult InvalidId() =>
        ApiControllerSupport.Error(this, 400, "知识库 ID 不合法");

    private static bool TryParseId(string text, out ulong id) =>
        ApiControllerSupport.TryParseUnsignedRouteId(text, out id) && id != 0;

    private static string CreateCommandError(string code, string message) =>
        code switch
        {
            "knowledge_base.create.invalid" => "知识库名称不能为空",
            _ => message
        };

    private static string UpdateCommandError(string code, string message) =>
        code switch
        {
            "knowledge_base.not_found" => "record not found",
            "knowledge_base.update.invalid" => "知识库名称不能为空",
            _ => message
        };

    private static string DeleteCommandError(string code, string message) =>
        code switch
        {
            "knowledge_base.documents_not_empty" => "知识库包含文档，无法删除",
            _ => message
        };

    private sealed record CreateBody(string? Name = null, string? Description = null);

    private sealed record UpdateBody(
        string? Name = null,
        string? Description = null,
        bool? RagEnabled = null);

    private sealed record RagEnabledBody(bool? RagEnabled = null);
}
