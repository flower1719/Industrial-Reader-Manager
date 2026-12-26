using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

internal static class EndpointHelpers
{
    public static IResult Error(int statusCode, string message, int? retryAfterSeconds = null) =>
        Results.Json(
            new ApiErrorResponse(message, retryAfterSeconds),
            HostJsonContext.Default.ApiErrorResponse,
            statusCode: statusCode);

    public static Task WriteErrorAsync(
        HttpContext httpContext,
        int statusCode,
        string message,
        CancellationToken ct,
        int? retryAfterSeconds = null)
    {
        httpContext.Response.StatusCode = statusCode;
        return httpContext.Response.WriteAsJsonAsync(
            new ApiErrorResponse(message, retryAfterSeconds),
            HostJsonContext.Default.ApiErrorResponse,
            contentType: null,
            cancellationToken: ct);
    }

    public static IResult Ok(bool ok = true) =>
        Results.Json(
            new ApiOkResponse(ok),
            HostJsonContext.Default.ApiOkResponse,
            statusCode: StatusCodes.Status200OK);

    public static async ValueTask<(bool Success, T? Value, string? ErrorMessage)> TryReadRequiredJsonAsync<T>(
        HttpContext httpContext,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct)
    {
        if (httpContext.Request.ContentLength is 0)
        {
            return (false, default, "请求体不能为空。");
        }

        try
        {
            var value = await JsonSerializer.DeserializeAsync(
                httpContext.Request.Body,
                jsonTypeInfo,
                ct).ConfigureAwait(false);

            if (value is null)
            {
                return (false, default, "请求体不能为空或格式无效。");
            }

            return (true, value, null);
        }
        catch (JsonException)
        {
            return (false, default, "请求体 JSON 格式无效。");
        }
        catch (NotSupportedException)
        {
            return (false, default, "请求体格式不受支持。");
        }
        catch (InvalidOperationException)
        {
            return (false, default, "请求体无法解析。");
        }
    }

    public static async ValueTask<(bool Success, T? Value, string? ErrorMessage)> TryReadOptionalJsonAsync<T>(
        HttpContext httpContext,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct)
    {
        if (httpContext.Request.ContentLength is 0)
        {
            return (true, default, null);
        }

        using var buffer = new MemoryStream();
        await httpContext.Request.Body.CopyToAsync(buffer, ct).ConfigureAwait(false);
        if (buffer.Length == 0)
        {
            return (true, default, null);
        }

        if (buffer.TryGetBuffer(out var segment) && IsAllWhitespaceUtf8(segment.AsSpan()))
        {
            return (true, default, null);
        }

        buffer.Position = 0;
        try
        {
            var value = await JsonSerializer.DeserializeAsync(buffer, jsonTypeInfo, ct).ConfigureAwait(false);
            return (true, value, null);
        }
        catch (JsonException)
        {
            return (false, default, "请求体 JSON 格式无效。");
        }
        catch (NotSupportedException)
        {
            return (false, default, "请求体格式不受支持。");
        }
        catch (InvalidOperationException)
        {
            return (false, default, "请求体无法解析。");
        }
    }

    public static string? GetOptionalString(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var values) || values.Count == 0)
        {
            return null;
        }

        var raw = values[0];
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static bool TryGetOptionalBool(IQueryCollection query, string key, out bool? value)
    {
        value = null;
        var raw = GetOptionalString(query, key);
        if (raw is null)
        {
            return true;
        }

        if (bool.TryParse(raw, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    public static bool TryGetOptionalDateTimeOffset(IQueryCollection query, string key, out DateTimeOffset? value)
    {
        value = null;
        var raw = GetOptionalString(query, key);
        if (raw is null)
        {
            return true;
        }

        if (DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
            out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    public static bool TryGetOptionalInt(IQueryCollection query, string key, int defaultValue, out int value)
    {
        value = defaultValue;
        var raw = GetOptionalString(query, key);
        if (raw is null)
        {
            return true;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool IsAllWhitespaceUtf8(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }
}
