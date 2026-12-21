using System;
using System.Collections.Generic;
using System.IO;
using static Game.Runtime.AOT.HotUpdateConsts;
using static Game.Runtime.AOT.HotUpdateUtils;

namespace Game.Runtime.AOT
{
    // 一次启动只选一个清单。Catalog 按清单隔离，Bundle 按内容共享。
    internal sealed class HotUpdateStore
    {
        private readonly string m_Root;
        private readonly string m_Inner;
        private readonly string m_Platform;
        private readonly string m_App;
        private readonly Dictionary<string, string> m_Paths = new Dictionary<string, string>();
        private FileManifest m_BuiltIn;
        private string m_InnerTag;
        private string m_Directory;
        private string m_Tag;
        private string Pointer => Path.Combine(m_Root, VersionFileName);
        private string Cache => Path.Combine(m_Root, "Cache");
        private string Releases => Path.Combine(m_Root, "Releases");

        public string ActiveTag => Read(Pointer)?.Trim();
        public string SelectedTag => m_Tag;
        public FileManifest Manifest { get; private set; }
        public string CatalogPath => Path.Combine(m_Directory, CatalogPrefix + Manifest.version + ".json");

        public HotUpdateStore(string root, string inner, string platform, string app)
        {
            m_Root = root;
            m_Inner = inner;
            m_Platform = platform;
            m_App = app;
        }

        // ① 包内资源随安装包分发，Android 的 jar:file 地址由启动协程读取。
        public void Scan(string json, string tag)
        {
            if (!TryTag(tag, out var version, out var digest)) return;
            m_BuiltIn = ParseManifest(json, version);
            if (!Compatible(m_BuiltIn, m_Platform, m_App)) m_BuiltIn = null;
            if (m_BuiltIn != null && TextMD5(json) == digest) m_InnerTag = tag;
        }

        public FileManifest FindManifest(string tag)
        {
            if (!TryTag(tag, out var version, out var digest)) return null;
            string path = Path.Combine(Releases, digest, FileListName);
            return ParseManifest(Read(path), version, digest);
        }

        // ② 联网时只写候选目录。清单可复用，断网时只认已提交的入口。
        public void Prepare(string tag, FileManifest manifest, string json)
        {
            if (!TryTag(tag, out _, out var digest) || !Compatible(manifest, m_Platform, m_App))
                throw new InvalidDataException("资源与当前平台或安装包不兼容");
            Select(tag, manifest, Path.Combine(Releases, digest));
            Directory.CreateDirectory(m_Directory);
            Directory.CreateDirectory(Cache);
            if (json != null) WriteAtomic(Path.Combine(m_Directory, FileListName), json);
        }

        private void Select(string tag, FileManifest manifest, string directory)
        {
            m_Tag = tag;
            Manifest = manifest;
            m_Directory = directory;
            m_Paths.Clear();
        }

        // ③ 断网时依次检查当前版、上一个已提交版本、完整首包。精简首包必须首次联网。
        public bool SelectOffline()
        {
            foreach (string path in new[] { Pointer, Pointer + ".bak" })
            {
                string tag = Read(path)?.Trim();
                if (!TryTag(tag, out var version, out var digest)) continue;
                var manifest = FindManifest(tag);
                string directory = Path.Combine(Releases, digest);
                if (manifest == null)
                {
                    // 兼容旧版本平铺沙盒。
                    directory = m_Root;
                    manifest = ParseManifest(Read(Path.Combine(m_Root, FileListName)), version, digest);
                }
                if (!Compatible(manifest, m_Platform, m_App)) continue;
                Select(tag, manifest, directory);
                if (manifest.files.TrueForAll(TryResolve)) return true;
            }
            if (m_InnerTag == null) return false;
            Select(m_InnerTag, m_BuiltIn, m_Inner);
            return m_BuiltIn.files.TrueForAll(TryResolve);
        }

        public string Destination(FileData file) => file.fileName.EndsWith(".bundle", StringComparison.Ordinal)
            ? Path.Combine(Cache, file.md5.ToLowerInvariant() + ".bundle")
            : Path.Combine(m_Directory, file.fileName);

        // ④ 只有被当前清单认可的资源才能参与重定向。命中旧缓存时无需迁移文件。
        public bool TryResolve(FileData file)
        {
            string name = file.fileName;
            bool bundle = name.EndsWith(".bundle", StringComparison.Ordinal);
            bool canUseBuiltIn = bundle || m_Directory == m_Inner;
            if (canUseBuiltIn && MatchesBuiltIn(file))
            {
                string packaged = Path.Combine(m_Inner, name);
                if (m_Inner.Contains("://") || Matches(packaged, file))
                {
                    m_Paths[name] = packaged;
                    return true;
                }
            }
            string path = Destination(file);
            if (!Matches(path, file))
            {
                if (!bundle) return false;
                path = Path.Combine(m_Root, name);
                if (!Matches(path, file)) return false;
            }
            m_Paths[name] = path;
            return true;
        }

        private bool MatchesBuiltIn(FileData file)
        {
            if (m_BuiltIn == null || !m_BuiltIn.Lookup.TryGetValue(file.fileName, out var original))
            {
                return false;
            }
            return original.size == file.size
                && string.Equals(original.md5, file.md5, StringComparison.OrdinalIgnoreCase);
        }

        public void RegisterDownload(FileData file) => m_Paths[file.fileName] = Destination(file);

        // 先按地址取文件名，再查已验证的路径。保留 Android 的 jar:file 协议。
        public string Redirect(string id)
        {
            if (!id.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                !id.StartsWith("ftp", StringComparison.OrdinalIgnoreCase)) return id;
            string name = Uri.UnescapeDataString(Path.GetFileName(new Uri(id).AbsolutePath));
            if (m_Paths.TryGetValue(name, out string path)) return LocalUri(path);
            if (name.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Catalog 引用了清单外的 Bundle: " + name);
            return id;
        }

        public static string LocalUri(string path) => path.Contains("://")
            ? path.Replace('\\', '/') : new Uri(Path.GetFullPath(path)).AbsoluteUri;

        // ⑤ 入口执行成功后只切换一个指针。相同版本重启不会覆盖上一版备份。
        public void Commit()
        {
            if (ActiveTag != m_Tag) WriteAtomic(Pointer, m_Tag, Pointer + ".bak");
        }

        private static string Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
