using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class BoundedProblemResponseTests
{
    [Theory]
    [InlineData(204, false)]
    [InlineData(204, true)]
    [InlineData(205, true)]
    [InlineData(304, false)]
    [InlineData(304, true)]
    public async Task BodylessStatuses_CompleteWithoutKestrelErrors(int status, bool bufferedBody)
    {
        var errors = new ErrorCollector();
        await using var app = CreateApp(errors);
        app.Run(async context =>
        {
            context.Response.StatusCode = status;
            if (status == 304) context.Response.ContentLength = 123;
            if (bufferedBody) await context.Response.WriteAsync("discard this body");
        });
        await app.StartAsync();
        using var client = new HttpClient();
        using var response = await client.GetAsync(app.Urls.Single());
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        if (status == 204) Assert.False(response.Content.Headers.Contains("Content-Length"));
        if (status == 304) Assert.Equal(123, response.Content.Headers.ContentLength);
        await app.StopAsync();
        Assert.Empty(errors.Errors);
    }

    [Theory]
    [InlineData("GET", 200, false)]
    [InlineData("GET", 400, false)]
    [InlineData("GET", 200, true)]
    [InlineData("HEAD", 200, false)]
    [InlineData("HEAD", 400, false)]
    [InlineData("HEAD", 200, true)]
    public async Task Responses_PreserveBodyLimitsAndHeadSemantics(string method, int status, bool exceedLimit)
    {
        var errors = new ErrorCollector();
        await using var app = CreateApp(errors);
        app.Run(async context =>
        {
            context.Response.StatusCode = status;
            await context.Response.WriteAsync(exceedLimit
                ? new string('x', checked((int)P2PolicyTestValues.CapacityPolicy().ApiResponseBytes + 1))
                : "hello");
        });
        await app.StartAsync();
        using var client = new HttpClient();
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), app.Urls.Single()));
        Assert.Equal(exceedLimit ? 500 : status, (int)response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (method == "HEAD")
        {
            Assert.Empty(body);
            Assert.True(response.Content.Headers.ContentLength > 0);
        }
        else if (exceedLimit) Assert.Contains("response_too_large", body);
        else if (status == 400) Assert.Contains("bad_request", body);
        else Assert.Equal("hello", body);
        await app.StopAsync();
        Assert.Empty(errors.Errors);
    }

    private static WebApplication CreateApp(ErrorCollector errors)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(errors);
        var app = builder.Build();
        app.UseOpenParrotBoundedProblemResponses(P2PolicyTestValues.CapacityPolicy());
        return app;
    }

    private sealed class ErrorCollector : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Enqueue(formatter(state, exception));
        }
    }
}
