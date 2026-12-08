using System;
using System.IO;

namespace EmojiManager
{
    /// <summary>
    /// 表情库路径处理
    /// </summary>
    internal static class LibraryPath
    {
        /// <summary>
        /// 把路径整理成统一形态：绝对路径 + 反斜杠分隔 + 无尾部多余分隔符。
        /// 库根若被写成 "D:/Pictures/表情包"，Directory.GetDirectories 会原样保留前缀再拼 '\'，
        /// 扫描结果就成了 '/' 与 '\' 混合的路径；这种路径能通过 Path.Exists，
        /// 但 explorer.exe 的 /select 只认 '\'，解析失败后会打开一个无关的默认目录。
        /// 非法路径原样返回，交由调用方按「路径不存在」处理
        /// </summary>
        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            try
            {
                var full = Path.GetFullPath(path);

                // 去掉尾部分隔符；"D:\"、"\\server\share\" 这类根路径除外，去掉后语义会变
                var root = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(root) && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                {
                    full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }

                return full;
            }
            catch
            {
                return path;
            }
        }
    }
}
