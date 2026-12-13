using System.IO;
using System.Text;

namespace HHelper;

/// <summary>
/// 命令行任务的结果文件。结果只写在文件里, 写不出去时带着全部内容抛出, 由命令行入口记进错误记录:
/// 不带输出路径时文件落在程序目录, 只剩一个退出码的话无从判断命令做没做。
/// </summary>
internal static class CommandReport
{
    public static void Write(string path, IReadOnlyList<string> lines)
    {
        var text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
        try
        {
            File.WriteAllText(path, text, new UTF8Encoding(true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"结果文件写不进去, 换一个有写权限的路径重新运行 ({path}): {e.Message}{Environment.NewLine}{text}", e);
        }
    }
}
