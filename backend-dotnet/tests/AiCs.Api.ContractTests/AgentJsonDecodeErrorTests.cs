using System.Text;
using System.Text.Json;
using AiCs.Api.Controllers;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiCs.Api.ContractTests;

public sealed class AgentJsonDecodeErrorTests
{
    [Theory]
    [InlineData("{", "unexpected EOF")]
    [InlineData("not-json", "invalid character 'o' in literal null (expecting 'u')")]
    [InlineData("{\"username\":}", "invalid character '}' looking for beginning of value")]
    [InlineData("{bad:1}", "invalid character 'b' looking for beginning of object key string")]
    [InlineData("{bad:1", "invalid character 'b' looking for beginning of object key string")]
    [InlineData("{'username':'x'}", "invalid character '\\'' looking for beginning of object key string")]
    [InlineData("{\"username\":\"x\",bad:1}", "invalid character 'b' looking for beginning of object key string")]
    [InlineData(
        "{\"username\":\"é\",bad:1}",
        "invalid character 'b' looking for beginning of object key string")]
    [InlineData(
        "{\"username\":\"你好\",bad:1}",
        "invalid character 'b' looking for beginning of object key string")]
    [InlineData(
        "{\"username\":\"😀\",bad:1}",
        "invalid character 'b' looking for beginning of object key string")]
    [InlineData(
        "{\n  \"username\": \"é\",\n  bad:1",
        "invalid character 'b' looking for beginning of object key string")]
    [InlineData(
        "{\"username\":1}",
        "json: cannot unmarshal number into Go struct field createAgentRequest.username of type string")]
    [InlineData("[]", "json: cannot unmarshal array into Go value of type controller.createAgentRequest")]
    [InlineData("", "EOF")]
    public async Task CreateAgentMapsMalformedJsonToGoDecoderErrorsWithoutDatabase(
        string json,
        string expectedError)
    {
        var result = await InvokeCreateAgentAsync(json);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal(expectedError, ErrorMessage(response.Value));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("nullx")]
    [InlineData("{\"username\":null,\"password\":null}garbage")]
    public async Task JsonNullWithTrailingDataIsValidAndFallsThroughToRequiredCredentialValidation(string json)
    {
        var result = await InvokeCreateAgentAsync(json);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("username and password are required", ErrorMessage(response.Value));
    }

    [Fact]
    public void DuplicateUsernameMapsToGoErrorMessageWithoutDatabase()
    {
        var controller = new AdminUsersController(
            null!,
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<AdminUsersController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        var mapping = typeof(AdminUsersController).GetMethod(
            "AgentCreationFailure",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        var result = Assert.IsType<ObjectResult>(mapping!.Invoke(controller, ["user.username_exists"]));

        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
        Assert.Equal("用户名已存在", ErrorMessage(result.Value));
    }

    private static async Task<IActionResult> InvokeCreateAgentAsync(string json)
    {
        var controller = new AdminUsersController(
            null!,
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<AdminUsersController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await controller.CreateAgent(CancellationToken.None);
    }

    private static string? ErrorMessage(object? response) =>
        JsonSerializer.SerializeToElement(response).GetProperty("Error").GetString();
}
