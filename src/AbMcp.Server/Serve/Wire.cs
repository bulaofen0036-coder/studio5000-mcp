using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace AbMcp.Server.Serve;

// Local, length-prefixed UTF-8 JSON. No project contents or arguments go to the log.
public static class Wire
{
    public const int Version = 1;
    public const int MaxBytes = 16 * 1024 * 1024;
    public static string PipeName => Environment.GetEnvironmentVariable("ABMCP_PIPE")
        ?? "abmcp-sdk3-" + UserSid; // 第 3 代：退役不被挂着的 lease 挡住（第 2 代的退役要等所有客户端断开，旧会话会一直挡住）
    /// <summary>每次构建不同。服务整机只有一个；前端用 hello 比对构建号，不一致就请旧服务退役（retire），空闲后由新版接管。</summary>
    public static string BuildId { get; } = typeof(Wire).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];
    /// <summary>构建时间 yyyyMMddHHmmss（UTC），比较新旧用；旧构建没有这个字段按空串算最旧。</summary>
    public static string BuiltUtc { get; } = typeof(Wire).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "AbMcpBuiltUtc")?.Value ?? "";
    /// <summary>旧代服务的整机互斥名：只探测（旧代服务还在就在 mode 里提示），不占用，免得旧会话拉不起自己的服务。</summary>
    public static readonly string[] OlderMutexes = [@"Global\abmcp-sdk-exclusive", @"Global\abmcp-sdk2-exclusive"];
    internal static string UserSid
    {
        get
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("abmcp serve 需要 Windows。");
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!.Value;
        }
    }
    internal static readonly JsonSerializerOptions Input = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };
    public static async Task WriteAsync(Stream stream, object value, CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, J.Opt);
        if (bytes.Length > MaxBytes) throw new FrameTooLargeException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0 || size > MaxBytes) throw new IOException("非法帧长度");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize<T>(bytes, Input) ?? throw new IOException("空 JSON 帧");
    }
    public static NamedPipeServerStream Listen() => new(PipeName, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}

internal sealed class FrameTooLargeException() : Exception("请求或响应超过 16 MiB。");

public sealed record Request(string Id, string Op, string? Name = null,
    Dictionary<string, JsonElement>? Arguments = null, int TimeoutMs = 3600000,
    string? Epoch = null, string? SessionId = null, string? Secret = null, int Version = Wire.Version);
public sealed record Response(string Id, bool Ok, JsonElement? Result = null, string? Code = null,
    string? Error = null)
{
    public static Response Success(string id, object? value) =>
        new(id, true, JsonSerializer.SerializeToElement(value, J.Opt));
    public static Response Fail(string id, string code, string error) => new(id, false, Code: code, Error: error);
}

public static class ServeLog
{
    static readonly object Gate = new();
    public static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "abmcp", "serve.log");
    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
                File.AppendAllText(PathName, $"{DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} {message}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"serve.log 写入失败：{e.Message}");
            }
        }
    }
}
