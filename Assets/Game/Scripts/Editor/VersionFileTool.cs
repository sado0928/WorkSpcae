using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game.Runtime.AOT;
using UnityEngine;
using static Game.Runtime.AOT.HotUpdateConsts;
using static Game.Runtime.AOT.HotUpdateUtils;

namespace Game.Editor
{
    // 只管理当前平台的文件。构建、发布、校验和回滚使用同一份清单。
    public static class VersionFileTool
    {
        [Serializable]
        private class CatalogData { public string[] m_InternalIds; }

        public static string ListName(string version) => string.Format(RemoteFileListName, version);

        public static string Current(string root)
        {
            string path = Path.Combine(root, VersionFileName);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }

        public static IEnumerable<string> Versions(string root)
        {
            if (!Directory.Exists(root)) return Array.Empty<string>();
            return Directory.GetFiles(root, FileListPrefix + "*.json")
                .Select(path => Path.GetFileNameWithoutExtension(path).Substring(FileListPrefix.Length))
                .Where(v => TryVersion(v, out _)).OrderByDescending(Version.Parse);
        }

        // ① 按版本精确选 Catalog，检查启动资源，收集它引用的全部 Bundle。
        private static HashSet<string> CatalogFiles(string root, string version)
        {
            if (!TryVersion(version, out _)) throw new InvalidDataException("资源版本必须为 x.y.z");
            string catalog = CatalogPrefix + version;
            string json = File.ReadAllText(Path.Combine(root, catalog + ".json"));
            var ids = JsonUtility.FromJson<CatalogData>(json)?.m_InternalIds;
            const string missingAssets = "Catalog 缺少 Hotfix、KeepNode 或 AOT 元数据，请检查分组";
            if (ids == null || !ids.Contains($"{ResBundlePath}/Hotfix/{HotfixDll}.bytes"))
            {
                throw new InvalidDataException(missingAssets);
            }
            if (!ids.Contains($"{ResBundlePath}/{KeepNode}"))
            {
                throw new InvalidDataException(missingAssets);
            }
            if (!ids.Any(id => id != null && id.StartsWith($"{ResBuildInPath}/Metadata/")))
            {
                throw new InvalidDataException(missingAssets);
            }

            var names = new HashSet<string>(StringComparer.Ordinal) { catalog + ".json", catalog + ".hash" };
            foreach (string id in ids.Distinct())
            {
                if (id == null || !id.EndsWith(".bundle", StringComparison.Ordinal)) continue;
                if (!Uri.TryCreate(id, UriKind.Absolute, out var url))
                {
                    throw new InvalidDataException("Bundle 必须使用 Remote.LoadPath: " + id);
                }
                if (url.Scheme != "https" && url.Scheme != "http")
                {
                    throw new InvalidDataException("Bundle 必须使用 Remote.LoadPath: " + id);
                }
                string name = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
                if (Path.GetFileName(name) != name || !names.Add(name))
                    throw new InvalidDataException("非法或重名的 Bundle: " + name);
            }
            return names;
        }

        // ② 按固定顺序生成全量清单。缺文件、空文件、无效摘要均中止发布。
        public static FileManifest Generate(string stage, string platform, string version, string minApp)
        {
            var result = new FileManifest { version = version, platform = platform, minAppVersion = minApp };
            foreach (string name in CatalogFiles(stage, version).OrderBy(n => n, StringComparer.Ordinal))
            {
                string path = Path.Combine(stage, name);
                if (!File.Exists(path)) throw new FileNotFoundException("未生成 " + name, path);
                result.files.Add(new FileData
                {
                    fileName = name, size = new FileInfo(path).Length, md5 = GetFileMD5(path)
                });
            }
            if (!ValidManifest(result, version)) throw new InvalidDataException("生成的资源清单无效");
            WriteAtomic(Path.Combine(stage, ListName(version)), JsonUtility.ToJson(result, true));
            return result;
        }

        // ③ 仅整包调用。先准备新的精简首包，完成后再交换自动生成的 Bundles 目录。
        public static void PreparePlayer(string stage, FileManifest full)
        {
            string target = Path.Combine(Application.streamingAssetsPath, BundleDirName);
            string next = Path.Combine(stage, "BuiltIn");
            Directory.CreateDirectory(next);
            var inner = new FileManifest
            {
                version = full.version, platform = full.platform, minAppVersion = full.minAppVersion
            };
            foreach (var file in full.files)
            {
                string name = file.fileName;
                bool include = name.StartsWith(CatalogPrefix)
                    || name.StartsWith(GroupPrefixBuildIn, StringComparison.OrdinalIgnoreCase);
                if (!include && !name.Contains(AddressableDataName))
                {
                    continue;
                }
                File.Copy(Path.Combine(stage, name), Path.Combine(next, name));
                inner.files.Add(file);
            }
            if (!ValidManifest(inner, full.version)) throw new InvalidDataException("首包缺少内置资源");
            WriteAtomic(Path.Combine(next, FileListName), JsonUtility.ToJson(inner, true));
            WriteAtomic(Path.Combine(next, VersionFileName), Tag(stage, full.version));
            Directory.CreateDirectory(Application.streamingAssetsPath);
            string previous = Path.Combine(stage, "PreviousBuiltIn");
            if (Directory.Exists(target)) Directory.Move(target, previous);
            try { Directory.Move(next, target); }
            catch
            {
                if (Directory.Exists(previous)) Directory.Move(previous, target);
                throw;
            }
        }

        public static FileManifest Read(string root, string version, string digest = null)
        {
            if (!TryVersion(version, out _)) throw new InvalidDataException("非法版本号");
            string json = File.ReadAllText(Path.Combine(root, ListName(version)));
            return ParseManifest(json, version, digest) ?? throw new InvalidDataException($"清单 {version} 损坏");
        }

        // 校验双向关系，避免 Catalog 需要的文件被清单遗漏。
        public static FileManifest Verify(string root, string version, string digest = null)
        {
            var manifest = Read(root, version, digest);
            if (!CatalogFiles(root, version).SetEquals(manifest.Lookup.Keys))
                throw new InvalidDataException("清单与 Catalog 的文件列表不一致");
            foreach (var file in manifest.files)
                if (!Matches(Path.Combine(root, file.fileName), file))
                    throw new InvalidDataException("文件缺失或损坏: " + file.fileName);
            return manifest;
        }

        private static string Tag(string root, string version)
        {
            string tag = version + "_" + GetFileMD5(Path.Combine(root, ListName(version)));
            if (!TryTag(tag, out _, out _)) throw new IOException("无法生成版本入口");
            return tag;
        }

        // ④ 相同内容直接复用，禁止覆盖其他版本引用的同名文件。
        public static string Publish(string stage, string root, FileManifest manifest)
        {
            Directory.CreateDirectory(root);
            string version = manifest.version;
            string list = Path.Combine(root, ListName(version));
            if (File.Exists(list)) throw new IOException($"资源版本 {version} 已存在，请递增版本号");
            int count = 0;
            long bytes = 0;
            foreach (var file in manifest.files)
            {
                string path = Path.Combine(root, file.fileName);
                if (Matches(path, file)) continue;
                if (File.Exists(path)) throw new IOException("同名文件内容冲突: " + file.fileName);
                File.Copy(Path.Combine(stage, file.fileName), path + ".tmp", true);
                if (!Matches(path + ".tmp", file)) throw new IOException("发布校验失败: " + file.fileName);
                File.Move(path + ".tmp", path);
                count++;
                bytes += file.size;
            }
            // 清单也先写临时文件。发布中断不会留下半份清单占用版本号。
            string source = Path.Combine(stage, ListName(version));
            string digest = GetFileMD5(source);
            File.Copy(source, list + ".tmp", true);
            if (!IsMD5(digest) || GetFileMD5(list + ".tmp") != digest)
                throw new IOException("清单复制校验失败");
            File.Move(list + ".tmp", list);
            try { Activate(root, version, manifest.platform, digest); }
            catch
            {
                // 此清单尚未生效，已校验的资源可以在重试时复用。
                File.Delete(list);
                throw;
            }
            return $"{version} 共 {manifest.files.Count} 项，本次新增 {count} 项 / {FormatBytes(bytes)}";
        }

        // ⑤ 发布和回滚只切换最后一个入口，不覆盖历史资源。
        public static void Activate(string root, string version, string platform, string digest = null)
        {
            var manifest = Verify(root, version, digest);
            if (!string.IsNullOrEmpty(manifest.platform) && manifest.platform != platform)
                throw new InvalidDataException("清单与当前平台不匹配");
            string path = Path.Combine(root, VersionFileName);
            string tag = Tag(root, version);
            if (Current(root) != tag) WriteAtomic(path, tag, path + ".bak");
        }

        // 仅删除选中清单的独占文件。当前版、上一版和其他未选版本都保留。
        public static int Remove(string root, string version)
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pointer in new[] { VersionFileName, VersionFileName + ".bak" })
            {
                string path = Path.Combine(root, pointer);
                if (pointer != VersionFileName && !File.Exists(path)) continue;
                if (!TryTag(File.ReadAllText(path).Trim(), out var active, out var digest) || active == version)
                    throw new InvalidOperationException("入口异常或所选版本仍在使用，已停止清理");
                Verify(root, active, digest);
            }
            foreach (string v in Versions(root))
                if (v != version) keep.UnionWith(Verify(root, v).Lookup.Keys);
            var remove = Verify(root, version).Lookup.Keys.Where(n => !keep.Contains(n)).ToList();
            File.Delete(Path.Combine(root, ListName(version)));
            foreach (string name in remove) File.Delete(Path.Combine(root, name));
            return remove.Count;
        }
    }
}
