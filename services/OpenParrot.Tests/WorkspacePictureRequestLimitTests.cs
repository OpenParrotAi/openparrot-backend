using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class WorkspacePictureRequestLimitTests
{
    [Theory]
    [InlineData("/pictures", 2 * 1024 * 1024, 200)]
    [InlineData("/pictures", 29 * 1024 * 1024, 413)]
    [InlineData("/ordinary", 2 * 1024 * 1024, 413)]
    [InlineData("/api/auth/test", 2 * 1024 * 1024, 413)]
    public async Task OnlyThePictureUploadGetsItsBoundedEnvelope(string path, int size, int expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseOpenParrotRequestCapacity(P2PolicyTestValues.CapacityPolicy());
        app.MapPost("/pictures", () => Results.Ok()).WithMetadata(new WorkspacePictureUploadRequestLimit());
        app.MapPost("/ordinary", () => Results.Ok());
        app.MapPost("/api/auth/test", () => Results.Ok()).WithMetadata(new WorkspacePictureUploadRequestLimit());
        await app.StartAsync();
        using var body = new ByteArrayContent(new byte[size]);
        using var response = await app.GetTestClient().PostAsync(path, body);
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task ChunkedPictureUploadsAlsoReceiveTheTransportBound()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseOpenParrotRequestCapacity(P2PolicyTestValues.CapacityPolicy());
        app.Run(_ => Task.CompletedTask);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new WorkspacePictureUploadRequestLimit()), "picture"));
        var feature = new LimitFeature();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
        await app.Build()(context);
        Assert.Equal(WorkspacePictureUploadRequestLimit.Bytes, feature.MaxRequestBodySize);
    }

    private sealed class LimitFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
