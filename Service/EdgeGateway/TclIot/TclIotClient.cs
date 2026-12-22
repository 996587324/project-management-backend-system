using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Model.EdgeGateway;

namespace Service;

/// <summary>固定访问 TCL 数据只读接口；不跟随登录重定向，不传播上游响应中的凭证。</summary>
public sealed class TclIotClient(HttpClient http)
{
    public const string Origin = "https://gz-iot.tcl.com";
    public async Task<JsonElement> ReadAsync(string token, TclIotDevice device, string path,
        object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Origin + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Referrer = new Uri(Origin + "/ruban_iot/device/viewDevice?id=" + Uri.EscapeDataString(device.PlatformDeviceId));
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        TclIotAuthTrace.Current?.Write($"验证接口 HTTP {(int)response.StatusCode}");
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new TclIotAuthenticationException();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"TCL 接口 HTTP {(int)response.StatusCode}，请检查平台连接或限流");
        // 先限制实际流大小，再解析，避免未声明 Content-Length 的响应无限占用内存。
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, cancellationToken)) > 0)
        {
            if (buffer.Length + count > 4 * 1024 * 1024) throw new InvalidOperationException("TCL 响应超过 4 MB 限制");
            buffer.Write(bytes, 0, count);
        }
        using var json = Parse(buffer.ToArray());
        if (!json.RootElement.TryGetProperty("code", out var code))
            throw new InvalidOperationException("TCL 未返回业务状态码，请检查认证");
        if (TclIotAuthTrace.Current is { } trace)
            trace.Write(int.TryParse(code.ToString(), out var numericCode) ? $"验证接口业务码 {numericCode}" : "验证接口返回非数字业务码");
        if (code.ToString() is "401" or "403") throw new TclIotAuthenticationException();
        if (code.ToString() != "0") throw new InvalidOperationException("TCL 业务请求失败（code=" + code.ToString()[..Math.Min(code.ToString().Length, 12)] + "）");
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("TCL 返回数据结构不完整");
        return data.Clone();
    }

    private static JsonDocument Parse(byte[] bytes)
    {
        try { return JsonDocument.Parse(bytes); }
        catch (JsonException) { throw new InvalidOperationException("TCL 未返回有效 JSON，可能需要重新认证"); }
    }

    public static object? Decode(string? raw, string type)
    {
        if (type is "Object" or "Array")
        {
            // 平台把复合参数放在字符串里。类型错误时保留上一份结构和子字段。
            if (string.IsNullOrWhiteSpace(raw)) throw new FormatException("结构化参数为空");
            try
            {
                using var json = JsonDocument.Parse(raw);
                var expected = type == "Object" ? JsonValueKind.Object : JsonValueKind.Array;
                if (json.RootElement.ValueKind != expected) throw new FormatException("JSON 参数结构不匹配");
                using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(raw))
                { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
                return Newtonsoft.Json.Linq.JToken.ReadFrom(reader, new Newtonsoft.Json.Linq.JsonLoadSettings
                { DuplicatePropertyNameHandling = Newtonsoft.Json.Linq.DuplicatePropertyNameHandling.Error });
            }
            catch (Exception ex) when (ex is JsonException or Newtonsoft.Json.JsonException)
            {
                throw new FormatException("结构化参数无法解析");
            }
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return type switch
        {
            "Boolean" => raw.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new FormatException("布尔值无法解析")
            },
            "Number" => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? number : throw new FormatException("数字无法解析"),
            "DateTime" => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? date.ToUniversalTime().ToString("O") : throw new FormatException("时间无法解析"),
            "String" => raw,
            _ => throw new FormatException("字段类型未配置")
        };
    }
}

public sealed class TclIotAuthenticationException(string message = "TCL 认证已失效，请更新平台凭证") : InvalidOperationException(message);
