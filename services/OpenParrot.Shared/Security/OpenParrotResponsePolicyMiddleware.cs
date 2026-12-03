using System.IO.Pipelines;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Shared.Security;

public static class OpenParrotResponsePolicyMiddleware
{
    public static IApplicationBuilder UseOpenParrotBoundedProblemResponses(
        this IApplicationBuilder app,
        OpenParrotCapacityPolicyOptions policy)
        => app.UseMiddleware<BoundedProblemResponseMiddleware>(policy);
}

internal sealed partial class BoundedProblemResponseMiddleware(
    RequestDelegate next,
    OpenParrotCapacityPolicyOptions policy)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.WebSockets.IsWebSocketRequest
            || context.Request.Path.StartsWithSegments("/api/streams", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>()
            ?? throw new InvalidOperationException("The HTTP response body feature is unavailable.");
        await using var delayed = new DelayedBodyFeature(policy.ApiResponseBytes);
        context.Features.Set<IHttpResponseBodyFeature>(delayed);
        try
        {
            await next(context);
            await delayed.CompleteAsync();
            var bytes = delayed.ToArray();
            context.Features.Set(original);
            if (context.Response.StatusCode >= 400)
            {
                bytes = CreateProblem(context, bytes);
                context.Response.ContentType = "application/problem+json";
            }
            await WriteResponseAsync(context, original, bytes);
        }
        catch (ResponseLimitExceededException ex)
        {
            await delayed.AbortAsync(ex);
            context.Features.Set(original);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/problem+json";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "https://openparrot.ai/problems/response-too-large",
                title = "Response exceeded its configured limit",
                status = StatusCodes.Status500InternalServerError,
                code = "response_too_large",
                traceId = context.TraceIdentifier
            });
            await WriteResponseAsync(context, original, bytes);
        }
        catch (Exception ex)
        {
            await delayed.AbortAsync(ex);
            context.Features.Set(original);
            throw;
        }
        finally
        {
            context.Features.Set(original);
        }
    }

    private static async Task WriteResponseAsync(HttpContext context, IHttpResponseBodyFeature original, byte[] bytes)
    {
        var status = context.Response.StatusCode;
        var bodyForbidden = status is >= 100 and < 200 or 204 or 205 or 304;
        if (status is >= 100 and < 200 or 204)
            context.Response.ContentLength = null;
        else if (status == 205)
            context.Response.ContentLength = 0;
        else if (status != 304)
            context.Response.ContentLength = bytes.Length;

        await original.StartAsync(context.RequestAborted);
        // Kestrel rejects even a zero-byte write for 204/304. HEAD retains
        // representation headers, but never sends the buffered representation.
        if (!bodyForbidden && !HttpMethods.IsHead(context.Request.Method) && bytes.Length > 0)
            await original.Stream.WriteAsync(bytes, context.RequestAborted);
        await original.CompleteAsync();
    }

    private static byte[] CreateProblem(HttpContext context, byte[] originalBody)
    {
        string? code = null;
        string? safeValidationError = null;
        Dictionary<string, string[]>? fieldErrors = null;
        try
        {
            using var json = JsonDocument.Parse(originalBody);
            if (json.RootElement.ValueKind == JsonValueKind.String)
            {
                code = MapLegacyCode(json.RootElement.GetString());
            }
            else if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (context.Response.StatusCode == 400
                    && HttpMethods.IsPut(context.Request.Method)
                    && context.Request.Path.StartsWithSegments("/api/admin/settings/providers", StringComparison.OrdinalIgnoreCase)
                    && json.RootElement.TryGetProperty("error", out var providerError)
                    && providerError.ValueKind == JsonValueKind.String)
                {
                    // Translate recognized validation categories; never reflect upstream text,
                    // URLs, credentials, or an exception message into the public response.
                    safeValidationError = providerError.GetString()?.Contains("not in the administrator allowlist", StringComparison.Ordinal) == true
                        ? "The provider origin is not in the administrator allowlist."
                        : "The provider configuration is invalid. Check the origin and credential policy.";
                    code = "provider_validation_failed";
                }
                if (safeValidationError is null && json.RootElement.TryGetProperty("code", out var codeValue)
                    && codeValue.ValueKind == JsonValueKind.String
                    && SafeCode().IsMatch(codeValue.GetString() ?? string.Empty))
                    code = codeValue.GetString();
                else if (safeValidationError is null && json.RootElement.TryGetProperty("error", out var legacyCode)
                    && legacyCode.ValueKind == JsonValueKind.String
                    && SafeCode().IsMatch(legacyCode.GetString() ?? string.Empty))
                    code = legacyCode.GetString();
                if (code is null)
                {
                    foreach (var propertyName in new[] { "error", "detail", "title" })
                    {
                        if (json.RootElement.TryGetProperty(propertyName, out var legacyMessage)
                            && legacyMessage.ValueKind == JsonValueKind.String
                            && MapLegacyCode(legacyMessage.GetString()) is { } mapped)
                        {
                            code = mapped;
                            break;
                        }
                    }
                }
                if (safeValidationError is null && json.RootElement.TryGetProperty("fieldErrors", out var errors)
                    && errors.ValueKind == JsonValueKind.Object)
                {
                    fieldErrors = errors.EnumerateObject()
                        .Where(property => SafeField().IsMatch(property.Name) && property.Value.ValueKind == JsonValueKind.Array)
                        .ToDictionary(
                            property => property.Name,
                            property => property.Value.EnumerateArray()
                                .Where(value => value.ValueKind == JsonValueKind.String)
                                .Select(value => Bound(value.GetString()))
                                .Where(value => value is not null)
                                .Cast<string>()
                                .Take(10)
                                .ToArray(),
                            StringComparer.Ordinal);
                }
            }
        }
        catch (JsonException) { }

        code ??= context.Response.StatusCode switch
        {
            400 => "bad_request",
            401 => "unauthorized",
            403 => "forbidden",
            404 => "not_found",
            405 => "method_not_allowed",
            409 => "conflict",
            413 => "request_body_too_large",
            422 => "validation_failed",
            429 => "rate_limited",
            502 => "upstream_failure",
            503 => "service_unavailable",
            _ => "request_failed"
        };
        var title = context.Response.StatusCode switch
        {
            400 => "Bad request", 401 => "Authentication required", 403 => "Access denied",
            404 => "Resource not found", 405 => "Method not allowed", 409 => "Conflict",
            413 => "Request body too large", 422 => "Validation failed", 429 => "Too many requests",
            502 => "Upstream service failed", 503 => "Service unavailable", _ => "Request failed"
        };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = $"https://openparrot.ai/problems/{code.Replace('_', '-')}",
            title,
            status = context.Response.StatusCode,
            code,
            traceId = context.TraceIdentifier,
            fieldErrors,
            error = safeValidationError,
            detail = safeValidationError
        });
    }

    private static string? Bound(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Length <= 512 ? value : value[..512];

    private static string? MapLegacyCode(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        if (message.Equals("Settings service is required to manage agents.", StringComparison.Ordinal))
            return "settings_service_required";
        if (message.Equals("description is required.", StringComparison.Ordinal)
            || message.Equals("model is required.", StringComparison.Ordinal))
            return "agent_validation_failed";
        if (message.Contains("not in the delegation allowlist", StringComparison.Ordinal))
            return "delegation_target_not_allowed";
        if (message.Contains("outputNodeIds", StringComparison.Ordinal)
            || message.Contains("finalNodeId", StringComparison.Ordinal)
            || message.Contains("Every node name", StringComparison.Ordinal))
            return "workflow_template_invalid";
        if (message.Contains("Settings validation failed", StringComparison.OrdinalIgnoreCase))
            return "settings_validation_failed";
        if (message.Equals("The workflow result service rejected the internal request.", StringComparison.Ordinal))
            return "workflow_result_upstream_rejected";
        return null;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeCode();
    [GeneratedRegex("^[A-Za-z0-9_.\\[\\]-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeField();

    private sealed class DelayedBodyFeature(long limit) : IHttpResponseBodyFeature, IAsyncDisposable
    {
        private readonly BoundedMemoryStream _stream = new(limit);
        private PipeWriter? _writer;
        public Stream Stream => _stream;
        public PipeWriter Writer => _writer ??= PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true));
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            await using var input = File.OpenRead(path);
            input.Position = offset;
            await input.CopyToAsync(_stream, cancellationToken);
        }
        public async Task CompleteAsync()
        {
            if (_writer is not null) await _writer.FlushAsync();
        }
        public byte[] ToArray() => _stream.ToArray();
        // Completing with an error discards pending PipeWriter buffers. Otherwise
        // disposal would try the oversized flush again after sending the problem.
        public ValueTask AbortAsync(Exception error) => _writer?.CompleteAsync(error) ?? ValueTask.CompletedTask;
        public async ValueTask DisposeAsync()
        {
            if (_writer is not null) await _writer.CompleteAsync();
            await _stream.DisposeAsync();
        }
    }

    private sealed class BoundedMemoryStream(long limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Ensure(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Ensure(buffer.Length);
            base.Write(buffer);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Ensure(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
        private void Ensure(int count)
        {
            if (count < 0 || Length > limit - count) throw new ResponseLimitExceededException();
        }
    }

    private sealed class ResponseLimitExceededException : IOException;
}
