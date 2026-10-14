using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace EmojiManager
{
    /// <summary>
    /// 程序设置管理类
    /// </summary>
    public class Settings
    {
        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "EmojiManager",
            "settings.json");

        /// <summary>
        /// 表情包根目录路径
        /// </summary>
        public string EmojiBasePath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "表情包");

        /// <summary>
        /// 快捷键修饰符
        /// </summary>
        public uint HotkeyModifiers { get; set; } // MOD_NONE

        /// <summary>
        /// 快捷键键码
        /// </summary>
        public uint HotkeyVirtualKey { get; set; } = 0x7B; // VK_F12

        /// <summary>
        /// 快捷键显示名称
        /// </summary>
        public string HotkeyDisplayName { get; set; } = "F12";

        /// <summary>
        /// 窗口位置 X
        /// </summary>
        public double WindowLeft { get; set; } = double.NaN; // NaN表示首次运行，使用默认位置

        /// <summary>
        /// 窗口位置 Y
        /// </summary>
        public double WindowTop { get; set; } = double.NaN; // NaN表示首次运行，使用默认位置

        /// <summary>
        /// 窗口宽度
        /// </summary>
        public double WindowWidth { get; set; } = 400;

        /// <summary>
        /// 窗口高度
        /// </summary>
        public double WindowHeight { get; set; } = 600;

        /// <summary>
        /// 是否钉住窗口
        /// </summary>
        public bool IsPinned { get; set; }

        /// <summary>
        /// 窗口状态
        /// </summary>
        public WindowState WindowState { get; set; } = WindowState.Normal;

        /// <summary>
        /// 最近使用表情上限数量
        /// </summary>
        public int RecentEmojisLimit { get; set; } = 20;

        /// <summary>
        /// 最近使用的表情列表（按使用顺序，最新的在前面）
        /// </summary>
        public List<string> RecentEmojis { get; set; } = [];

        /// <summary>
        /// 是否按创建时间排序图片（从最新到最老）
        /// </summary>
        public bool SortImagesByTime { get; set; }

        /// <summary>
        /// 是否启用按文件名搜索功能
        /// </summary>
        public bool EnableFilenameSearch { get; set; }

        /// <summary>
        /// 基础缩略图尺寸（像素）
        /// </summary>
        public int BaseThumbnailSize { get; set; } = 80;

        /// <summary>
        /// 是否启用Ctrl+滚轮调整缩略图大小
        /// </summary>
        public bool EnableCtrlScrollResize { get; set; } = true;

        /// <summary>
        /// 是否启用剪贴板兼容模式（同时写入图片数据以兼容旧版QQ）
        /// </summary>
        public bool EnableLegacyClipboardCompatibility { get; set; }

        /// <summary>
        /// 最近使用表情分组的缩放比例
        /// </summary>
        public double RecentEmojiScale { get; set; } = 1.0;

        /// <summary>
        /// 自动粘贴的目标进程（进程名包含其中任一项即可，忽略大小写与 .exe 后缀）。
        /// 为空时点击表情只复制不粘贴
        /// </summary>
        public List<string> PasteTargetProcesses { get; set; } = ["QQ"];

        /// <summary>
        /// 忽略的目录名（任意层级按目录名匹配，忽略大小写），这些目录不显示为表情分组
        /// </summary>
        public List<string> IgnoredDirectories { get; set; } = [];

        /// <summary>
        /// 加载设置
        /// </summary>
        public static Settings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    var settings = JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();
                    settings.NormalizeLibraryPaths();
                    return settings;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"加载设置失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            return new Settings();
        }

        /// <summary>
        /// 保存设置
        /// </summary>
        public void Save()
        {
            try
            {
                var directory = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                NormalizeLibraryPaths();
                var json = JsonSerializer.Serialize(this, JsonOptions);
                File.WriteAllText(SettingsPath, json);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"保存设置失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// 归一化表情库根路径，以及包含库根的最近使用列表（去掉空项与归一化后重复的项）。
        /// 在读写设置时调用，保证扫描结果与最近使用列表中的路径形态一致
        /// </summary>
        private void NormalizeLibraryPaths()
        {
            EmojiBasePath = LibraryPath.Normalize(EmojiBasePath);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized = new List<string>(RecentEmojis.Count);
            foreach (var path in RecentEmojis)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var normalizedPath = LibraryPath.Normalize(path);
                if (seen.Add(normalizedPath))
                {
                    normalized.Add(normalizedPath);
                }
            }
            RecentEmojis = normalized;
        }

        /// <summary>
        /// 获取设置文件路径
        /// </summary>
        public static string GetSettingsPath()
        {
            return SettingsPath;
        }

        /// <summary>
        /// 添加最近使用的表情
        /// </summary>
        /// <param name="emojiPath">表情图片路径</param>
        public void AddRecentEmoji(string emojiPath)
        {
            if (string.IsNullOrEmpty(emojiPath) || !File.Exists(emojiPath))
                return;

            // 如果限制为0，表示关闭功能，清空列表并退出
            if (RecentEmojisLimit == 0)
            {
                if (RecentEmojis.Count > 0)
                {
                    RecentEmojis.Clear();
                    Save();
                }
                return;
            }

            // 移除已存在的相同表情（如果有）
            RecentEmojis.Remove(emojiPath);

            // 在列表前端插入新表情
            RecentEmojis.Insert(0, emojiPath);

            // 限制列表长度
            while (RecentEmojis.Count > RecentEmojisLimit)
            {
                RecentEmojis.RemoveAt(RecentEmojis.Count - 1);
            }

            // 自动保存
            Save();
        }

        /// <summary>
        /// 从最近使用表情列表中移除指定表情
        /// </summary>
        /// <param name="emojiPath">要移除的表情图片路径</param>
        public void RemoveRecentEmoji(string emojiPath)
        {
            if (!string.IsNullOrEmpty(emojiPath))
            {
                RecentEmojis.Remove(emojiPath);
            }
        }

        /// <summary>
        /// 清理无效的最近表情（文件不存在的）
        /// </summary>
        public void CleanupRecentEmojis()
        {
            RecentEmojis.RemoveAll(path => !File.Exists(path));
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
    }
} 
