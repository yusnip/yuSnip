using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Core;

namespace ScreenCaptureTool;

/// <summary>
/// macOS 单实例命令转发：通过当前用户专属 Unix domain socket，把第二实例收到的
/// <c>-a</c>/<c>-r</c>/<c>-f</c> 参数交给主实例执行（与 Windows <c>CommandIpc</c> 对齐）。
/// </summary>
internal static class MacCommandIpc
{
    private static readonly object Gate = new();
    private static Socket? _server;
    private static CancellationTokenSource? _cts;

    [DllImport("libc")]
    private static extern uint getuid();

    private static string SocketPath => $"/tmp/yusnip-{getuid()}.sock";

    public static void Start(Action<string> onMessage)
    {
        lock (Gate)
        {
            if (_server != null) return;
            try
            {
                string path = SocketPath;
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Bind(new UnixDomainSocketEndPoint(path));
                socket.Listen(8);
                try
                {
                    File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch { }
                _server = socket;
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                _ = Task.Run(() => AcceptLoopAsync(socket, onMessage, ct));
                AppLogger.Info("MacCommandIpc: 已监听 " + path);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MacCommandIpc: 启动监听失败: " + ex.Message);
            }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            try { _cts?.Cancel(); } catch { }
            try { _server?.Dispose(); } catch { }
            _server = null;
            _cts = null;
            try { File.Delete(SocketPath); } catch { }
        }
    }

    private static async Task AcceptLoopAsync(Socket server, Action<string> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await server.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
            catch (Exception ex)
            {
                AppLogger.Warn("MacCommandIpc: accept 异常: " + ex.Message);
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, onMessage), CancellationToken.None);
        }
    }

    private static async Task HandleClientAsync(Socket client, Action<string> onMessage)
    {
        try
        {
            using (client)
            {
                var buffer = new byte[8192];
                using var ms = new MemoryStream();
                while (ms.Length <= 1_048_576)
                {
                    int n = await client.ReceiveAsync(buffer, SocketFlags.None).ConfigureAwait(false);
                    if (n <= 0) break;
                    ms.Write(buffer, 0, n);
                }
                string message = Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\0', '\r', '\n');
                if (!string.IsNullOrWhiteSpace(message)) onMessage(message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MacCommandIpc: 读取命令失败: " + ex.Message);
        }
    }

    public static bool TrySend(string message, int timeoutMs = 1000)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var endpoint = new UnixDomainSocketEndPoint(SocketPath);
            if (!socket.ConnectAsync(endpoint).Wait(timeoutMs)) return false;
            socket.SendTimeout = timeoutMs;
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            int sent = 0;
            while (sent < bytes.Length)
                sent += socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            try { socket.Shutdown(SocketShutdown.Send); } catch { }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
