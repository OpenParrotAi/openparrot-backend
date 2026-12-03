using System.Net.Sockets;
using OpenParrot.Monitor.SocketProxy;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;

using OpenParrot.Shared.Configuration;

var builder = WebApplication.CreateBuilder(args);
OpenParrotPolicyConfiguration.AddPolicyFile(builder.Configuration);
builder.Services.AddSingleton(_ =>
{
    var socketPath = builder.Configuration["OpenParrot:DockerSocketPath"] ?? "/var/run/docker.sock";
    var handler = new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    };
    return new HttpClient(handler) { BaseAddress = new Uri("http://docker") };
});

var app = builder.Build();
OpenParrotPolicyConfiguration.LogEffectivePolicy(app);
app.UseOpenParrotEndpointPolicyEnforcement();

app.MapGet("/healthz", async (HttpClient docker, CancellationToken ct) =>
{
    try
    {
        using var response = await docker.GetAsync("/_ping", ct);
        return response.IsSuccessStatusCode ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503);
    }
    catch
    {
        return Results.StatusCode(503);
    }
}).WithOpenParrot(m => { m.Summary = "Check Docker socket proxy health"; m.Public = true; });

app.Map("/{**path}", async (HttpContext context, HttpClient docker) =>
{
    if (!DockerProxyPolicy.IsMethodAllowed(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers.Allow = "GET";
        return;
    }

    var path = context.Request.Path.Value ?? string.Empty;
    var query = context.Request.Query.ToDictionary(item => item.Key, item => item.Value.ToString(), StringComparer.Ordinal);
    var upstreamPath = DockerProxyPolicy.ResolveGetPath(path, query);

    if (upstreamPath is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    try
    {
        using var response = await docker.GetAsync(upstreamPath, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is not null)
        {
            context.Response.ContentType = response.Content.Headers.ContentType.ToString();
        }
        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch
    {
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
    }
}).WithOpenParrot(m => { m.Summary = "Proxy allowlisted Docker read operations"; m.Public = true; });

app.ValidateOpenParrotEndpointPolicies();
app.Run();

public partial class Program;
