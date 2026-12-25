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
    [InlineData(
        "{\"username\":1}",
        "json: cannot unmarshal number into Go struct field createAgentRequest.username of type string")]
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

    [Fact]
    public async Task JsonNullIsValidAndFallsThroughToRequiredCredentialValidation()
    {
        var result = await InvokeCreateAgentAsync("null");

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("username and password are required", ErrorMessage(response.Value));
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
