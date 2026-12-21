using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace Game.Runtime.AOT
{
    /// <summary>
    /// 常量定义
    /// </summary>
    public static class HotUpdateConsts
    {
        // 目录路径
        public const string ResBundlePath = "Assets/ResBundle";
        public const string ResBuildInPath = "Assets/ResBuildIn";
        
        // Addressables Group 前缀
        public const string GroupPrefixBundle = "ResBundle_";
        public const string GroupPrefixBuildIn = "ResBuildIn_";
        
        // 资源标签 (Labels)
        public const string LabelDefault = "default";

        // 构建输出相关
        public const string BundleDirName = "Bundles";
        public const string FileListName = "filelist.json";
        public const string VersionFileName = "version.txt";

        public const string HotfixDll = "Game.Runtime.Hotfix.dll";
        public const string KeepNode = "Prefabs/KeepNode.prefab";
        public const string RemoteFileListName = "filelist_{0}.json";
        // 特殊资源识别
        public const string CatalogPrefix = "catalog_";
        public const string FileListPrefix = "filelist_";
        public const string AddressableDataName = "addressableassetsdata";
        public const string ResBuildInName = "resbuildin";
    }
    
    // ===================================================================================
    // 静态工具类
    // ===================================================================================
    public static class HotUpdateUtils
    {
        // 版本号同时用于文件名，只接受规范的三段十进制数字。
        public static bool TryVersion(string text, out Version version)
        {
            version = null;
            if (text == null || !Regex.IsMatch(text, @"\A[0-9]+\.[0-9]+\.[0-9]+\z"))
            {
                return false;
            }
            return Version.TryParse(text, out version) && version.ToString() == text;
        }

        public static bool TryTag(string tag, out string version, out string digest)
        {
            string[] parts = (tag ?? "").Split('_');
            version = parts[0];
            digest = parts.Length == 2 ? parts[1].ToLowerInvariant() : "";
            return TryVersion(version, out _) && IsMD5(digest);
        }

        public static bool IsMD5(string text) =>
            text != null && Regex.IsMatch(text, @"\A[0-9a-fA-F]{32}\z");

        public static string TextMD5(string text)
        {
            using var md5 = MD5.Create();
            return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(text)))
                .Replace("-", "").ToLowerInvariant();
        }

        // JSON 保留原始换行和空格。包内精简清单不能套用远端完整清单的摘要。
        public static FileManifest ParseManifest(string json, string version, string digest = null)
        {
            if (string.IsNullOrEmpty(json))
            {
                return null;
            }
            if (digest != null && TextMD5(json) != digest)
            {
                return null;
            }
            try
            {
                var manifest = JsonUtility.FromJson<FileManifest>(json);
                return ValidManifest(manifest, version) ? manifest : null;
            }
            catch (ArgumentException) { return null; }
        }

        // ServerData 按文件名平铺，不允许路径、重名或非本版本的 Catalog。
        public static bool ValidManifest(FileManifest manifest, string version)
        {
            if (manifest?.files == null || manifest.version != version)
            {
                return false;
            }
            if (!TryVersion(version, out var resource))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(manifest.minAppVersion))
            {
                if (!TryVersion(manifest.minAppVersion, out var minimum) || minimum.Major != resource.Major)
                {
                    return false;
                }
            }

            string catalog = HotUpdateConsts.CatalogPrefix + version;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.files)
            {
                if (file == null || file.size <= 0)
                {
                    return false;
                }
                if (!IsMD5(file.md5) || string.IsNullOrEmpty(file.fileName))
                {
                    return false;
                }
                if (!names.Add(file.fileName))
                {
                    return false;
                }
                if (sizes.TryGetValue(file.md5, out long size) && size != file.size)
                {
                    return false;
                }
                sizes[file.md5] = file.size;

                bool isCatalog = file.fileName == catalog + ".json" || file.fileName == catalog + ".hash";
                if (!isCatalog && !Regex.IsMatch(file.fileName, @"\A[\w-][\w.-]*\.bundle\z"))
                {
                    return false;
                }
            }
            if (names.Count <= 2)
            {
                return false;
            }
            return names.Contains(catalog + ".json") && names.Contains(catalog + ".hash");
        }

        // 旧清单没有平台和最低版本字段，沿用原来的主版本兼容规则。
        public static bool Compatible(FileManifest manifest, string platform, string appVersion)
        {
            if (manifest == null || !TryVersion(appVersion, out var app))
            {
                return false;
            }
            if (!TryVersion(manifest.version, out var resource) || resource.Major != app.Major)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(manifest.platform) && manifest.platform != platform)
            {
                return false;
            }
            if (string.IsNullOrEmpty(manifest.minAppVersion))
            {
                return true;
            }
            return TryVersion(manifest.minAppVersion, out var minimum) && app >= minimum;
        }

        public static bool Matches(string path, FileData file)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.size)
            {
                return false;
            }
            return string.Equals(GetFileMD5(path), file.md5, StringComparison.OrdinalIgnoreCase);
        }

        // 临时文件和正式文件放在同一目录，最后一次替换才改变版本入口。
        public static void WriteAtomic(string path, string text, string backup = null)
        {
            File.WriteAllText(path + ".tmp", text, new UTF8Encoding(false));
            CommitFile(path, backup);
        }

        public static void CommitFile(string path, string backup = null)
        {
            if (File.Exists(path))
            {
                File.Replace(path + ".tmp", path, backup);
            }
            else
            {
                File.Move(path + ".tmp", path);
            }
        }

        public static string GetFileMD5(string filePath)
        {
            try
            {
                using (var md5 = MD5.Create())
                {
                    using (var stream = File.OpenRead(filePath))
                    {
                        byte[] hash = md5.ComputeHash(stream);
                        StringBuilder sb = new StringBuilder();
                        for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                        return sb.ToString();
                    }
                }
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }
        
        public static string FormatBytes(long bytes)
        {
            string[] suffixes = { "B", "KB", "MB", "GB" };
            int suffixIndex = 0;
            double size = bytes;
        
            while (size >= 1024 && suffixIndex < suffixes.Length - 1)
            {
                size /= 1024;
                suffixIndex++;
            }
        
            return $"{size:0.##} {suffixes[suffixIndex]}";
        }
    }
    
    // ===================================================================================
    // 数据结构 (保持引用兼容)
    // ===================================================================================
    [Serializable]
    public class FileData { public string fileName; public string md5; public long size; }
    
    [Serializable]
    public class FileManifest
    {
        public string version;
        public string platform;
        public string minAppVersion;
        public List<FileData> files = new List<FileData>();
        [NonSerialized] private Dictionary<string, FileData> m_Lookup;
        public Dictionary<string, FileData> Lookup {
            get {
                if (m_Lookup == null) {
                    m_Lookup = new Dictionary<string, FileData>();
                    foreach (var f in files) m_Lookup[f.fileName] = f;
                }
                return m_Lookup;
            }
        }
    }

    /// <summary>
    /// 版本号 
    /// </summary>
    public struct SemVer
    {
        public int Major; public int Minor; public int Patch;
        public static SemVer Parse(string version) {
            SemVer sv = new SemVer();
            if (string.IsNullOrEmpty(version)) return sv;
            string[] parts = version.Split('.');
            if (parts.Length >= 1) int.TryParse(parts[0], out sv.Major);
            if (parts.Length >= 2) int.TryParse(parts[1], out sv.Minor);
            if (parts.Length >= 3) int.TryParse(parts[2], out sv.Patch);
            return sv;
        }
    }
    
}
