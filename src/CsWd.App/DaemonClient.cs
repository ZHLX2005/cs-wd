using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace CsWd;

/// <summary>
/// named pipe 客户端：一次请求一条连接（与 daemon 协议一致：JSON Lines）。
/// </summary>
public static class DaemonClient
{
    private const string PipeName = "cs-wd-daemon";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static bool Alive
    {
        get
        {
            try { using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous); c.Connect(150); return c.IsConnected; }
            catch { return false; }
        }
    }

    /// <summary>daemon 不在则拉起（幂等，daemon 自带单实例探测）。</summary>
    public static void EnsureDaemon()
    {
        if (Alive) return;
        var candidates = new List<string>(4)
        {
            // winget portable / 解压即用 / 发布目录：与 App 同目录随 zip 一起分发
            Path.Combine(AppContext.BaseDirectory, "cs-wd-daemon.exe"),
            // winget portable 通过 Links\cs-wd.exe 符号链接启动时，BaseDirectory 指向 Links；
            // 解析真实 exe 目录才能找到包目录里的 daemon
            ResolveExeDirDaemon(Environment.ProcessPath),
            // 固定安装位置（publish.ps1 / dev.ps1 布局）
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs-wd", "cs-wd-daemon.exe"),
            // 开发期：仓库根 bin/cs-wd-daemon.exe（BaseDirectory = src/CsWd.App/bin/<cfg>/<tfm>/）
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bin", "cs-wd-daemon.exe")),
        };
        foreach (var exe in candidates.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
                return;
            }
            catch { /* 忽略，继续找下一个 */ }
        }
    }

    private static string? ResolveExeDirDaemon(string? processPath)
    {
        if (string.IsNullOrEmpty(processPath)) return null;
        try
        {
            var target = File.ResolveLinkTarget(processPath, returnFinalTarget: true);
            var dir = target is null ? Path.GetDirectoryName(processPath) : Path.GetDirectoryName(target.FullName);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "cs-wd-daemon.exe");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 要求 daemon 结束全部后台任务并退出（App 退出时调用）。
    /// 发完 shutdown 请求后轮询管道直到消失（最多等待 <paramref name="waitMs"/>），
    /// 避免旧 daemon 还占着管道名、下次启动误判为「已在运行」。
    /// daemon 未运行或已退出时静默返回。
    /// </summary>
    public static void Shutdown(int waitMs = 2000)
    {
        NamedPipeClientStream? pipe = null;
        try
        {
            pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(400);
            var bytes = Encoding.UTF8.GetBytes("{\"op\":\"shutdown\"}\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs && Alive)
                Thread.Sleep(40);
        }
        catch
        {
            /* daemon 没在跑 / 连接失败：无需清理 */
        }
        finally
        {
            pipe?.Dispose();
        }
    }

    /// <summary>发送一个请求对象，返回响应 JSON 文档。失败抛异常。连接竞态时自动重试。</summary>
    public static async Task<JsonElement> RequestAsync(object request, CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await RequestOnceAsync(request, ct);
            }
            catch (TimeoutException) when (attempt < 2)
            {
                await Task.Delay(120, ct); // pipe pending 实例刚好被占用的瞬时竞态
            }
        }
    }

    private static async Task<JsonElement> RequestOnceAsync(object request, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(2000, ct);
        var json = JsonSerializer.Serialize(request, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        await pipe.WriteAsync(bytes, ct);
        await pipe.FlushAsync(ct);

        using var reader = new StreamReader(pipe, Encoding.UTF8);
        var line = await reader.ReadLineAsync(ct) ?? throw new IOException("daemon closed");
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            var err = root.TryGetProperty("error", out var e) ? e.GetString() : "unknown error";
            throw new InvalidOperationException(err);
        }
        // 必须在 doc 释放前克隆
        return root.GetProperty("data").Clone();
    }
}
