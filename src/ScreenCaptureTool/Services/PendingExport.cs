using System;
using System.IO;

namespace ScreenCaptureTool.Services;

/// <summary>在目标目录生成完整文件后再提交。只有另存为对话框确认的原路径允许替换。</summary>
internal sealed class PendingExport : IDisposable
{
    private readonly string _destination;
    public string TemporaryPath { get; }

    public PendingExport(string destination)
    {
        _destination = Path.GetFullPath(destination);
        string directory = Path.GetDirectoryName(_destination)!;
        Directory.CreateDirectory(directory);
        TemporaryPath = Path.Combine(directory, $".yusnip-{Guid.NewGuid():N}{Path.GetExtension(destination)}");
    }

    public string Commit(bool overwrite = false)
    {
        string path = _destination;
        for (int suffix = 1; ; suffix++)
        {
            try
            {
                File.Move(TemporaryPath, path, overwrite);
                return path;
            }
            catch (IOException ex) when (!overwrite && (ex.HResult & 0xffff) is 80 or 183)
            {
                // Windows ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS。并发快存也不能覆盖另一份成品。
                path = Path.Combine(Path.GetDirectoryName(_destination)!,
                    $"{Path.GetFileNameWithoutExtension(_destination)}_{suffix}{Path.GetExtension(_destination)}");
            }
        }
    }

    public void Dispose()
    {
        try { File.Delete(TemporaryPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
