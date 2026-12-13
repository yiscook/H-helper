using System.IO;
using System.Text;

namespace HHelper.Config;

/// <summary>
/// 程序日志。面板上每一步操作的标题、执行结果与原因都写在这里, 排查切换问题时要用,
/// 超过大小上限后轮转一次。
/// </summary>
public static class LogBook
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();

    /// <summary>为 false 时不写文件, 用于只渲染界面的快照模式。</summary>
    public static bool Enabled { get; set; } = true;

    public static string FilePath => Path.Combine(AppConfig.Folder, "log.txt");

    public static void Append(string line)
    {
        if (!Enabled)
            return;
        try
        {
            lock (Gate)
            {
                var path = FilePath;
                var rotated = Path.Combine(AppConfig.Folder, "log.prev.txt");
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    File.Move(path, rotated, overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (Exception)
        {
            // 日志写不进去时不影响操作本身
        }
    }
}
