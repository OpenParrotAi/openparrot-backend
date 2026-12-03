using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.External;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Configuration;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolRunnerRouteClientTests
{
    [Fact]
    public void RequestValidator_RejectsNullDigestAndControlCharactersWithoutThrowing()
    {
        var request = new ToolRunnerExecutionRequest(
            "tool-123",
            "external-test",
            null!,
            "{}",
            new ToolRunnerExecutionContext(
                "agent-a",
                ChannelKind.App,
                "run-a\nforged",
                "call-a"),
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.NotNull(ToolRunnerRequestValidator.Validate(request));
        Assert.NotNull(ToolRunnerRequestValidator.Validate(request with
        {
            DefinitionDigest = new string('a', 64)
        }));
    }

    [Fact]
    public async Task ExternalToolRunner_ReleaseLockRejectsBeforeCreatingARequest()
    {
        var calls = 0;
        var runner = CreateRunner(new RecordingHandler(_ =>
        {
            calls++;
            throw new InvalidOperationException("No outbound request is allowed.");
        }));
        var result = await runner.RunAsync(CreateRequest(), CreateExternalDefinition(), CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.PolicyDenied, result.FailureKind);
        Assert.Equal("external_tools_disabled", result.Failure?.Code);
        Assert.Equal(0, calls);
    }

    private static ExternalToolRunner CreateRunner(HttpMessageHandler handler)
    {
        var configuration = P2PolicyTestValues.ToolRunnerConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:ToolRunnerBaseUrl"] = "http://tool-runner.test"
        });
        return new ExternalToolRunner(
            configuration,
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<ExternalToolRunner>.Instance);
    }

    private static async Task<string> ReadMultipartPartAsync(HttpContent content, string name)
    {
        var multipart = Assert.IsType<MultipartFormDataContent>(content);
        var part = Assert.Single(multipart, item => string.Equals(
            item.Headers.ContentDisposition?.Name?.Trim('"'), name, StringComparison.Ordinal));
        return await part.ReadAsStringAsync();
    }

    private static HttpResponseMessage MultipartResponse(ToolRunnerExecutionResponse response) =>
        MultipartResponseBytes(JsonSerializer.SerializeToUtf8Bytes(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static HttpResponseMessage MultipartResponseBytes(byte[] resultJson)
    {
        var multipart = new MultipartFormDataContent("openparrot-test");
        multipart.Add(new ByteArrayContent(resultJson), "result");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = multipart };
    }

    private static ToolExecutionRequest CreateRequest() => new(
        AgentId: "agent-a",
        Channel: ChannelKind.App,
        RunId: "run-a",
        ToolCallId: "call-a",
        ToolName: "external-test",
        ArgumentsJson: "{\"query\":\"safe\"}");

    private static ToolDefinition CreateExternalDefinition() => new(
        Name: "external-test",
        Description: "test",
        JsonSchema: "{\"type\":\"object\"}",
        ExecutionKind: "external",
        TimeoutMs: 30_000,
        Command: new ExternalToolCommand(
            Path: "commands/secret-tool.sh",
            ParametersSchema: "{\"type\":\"object\"}",
            Sandbox: ExternalToolSandboxMode.GVisor,
            InheritEnvironment: false),
        RuntimeConfigSchema:
        [
            new ExternalToolRuntimeConfigField(
                "apiKey",
                "API key",
                "EXTERNAL_API_KEY",
                ExternalToolRuntimeConfigFieldType.Secret)
        ]);

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request);
    }
}
