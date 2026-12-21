using System;
using System.IO;
using System.Linq;
using Game.Runtime.AOT;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build.Reporting;
using UnityEngine;
using static Game.Runtime.AOT.HotUpdateUtils;

namespace Game.Editor
{
    // 编辑器和命令行使用相同的参数与校验规则。
    internal sealed class GameBuildOptions
    {
        public bool Full;
        public string AppVersion;
        public string ResourceVersion;
        public int AndroidCode;
        public string IOSBuild;
        public BuildTarget Target = EditorUserBuildSettings.activeBuildTarget;
        public string Platform => Target.ToString();
        public string Output => Path.Combine("Builds", Platform);
        public string Baseline => Path.Combine(Output, "Baselines", AppVersion + ".json");
    }

    internal static class GameBuildPipeline
    {
        public static string ServerRoot
        {
            get
            {
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                if (settings == null) throw new InvalidOperationException("请先创建 Addressables Settings");
                string root = settings.RemoteCatalogBuildPath.GetValue(settings);
                if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("缺少远端构建路径");
                return Path.GetFullPath(root);
            }
        }

        // ① 在修改工程设置前拦截无效版本、错误平台及缺失的整包基线。
        public static void Validate(GameBuildOptions options)
        {
            if (options.Target != EditorUserBuildSettings.activeBuildTarget)
                throw new InvalidOperationException("目标平台已变化，请重新打开构建设置");
            bool mobile = options.Target == BuildTarget.Android || options.Target == BuildTarget.iOS;
            if (!mobile && options.Target != BuildTarget.StandaloneWindows64)
            {
                throw new NotSupportedException("当前支持 Windows x64、Android 和 iOS 工程导出");
            }
            const string versionError = "安装包和资源版本应为 x.y.z 且主版本相同";
            if (!TryVersion(options.AppVersion, out var app) || !TryVersion(options.ResourceVersion, out var res))
            {
                throw new InvalidDataException(versionError);
            }
            if (app.Major != res.Major)
            {
                throw new InvalidDataException(versionError);
            }
            if (options.Full)
            {
                if (options.Target == BuildTarget.Android && options.AndroidCode <= 0)
                {
                    throw new InvalidDataException("Android Version Code 必须为正整数");
                }
                if (options.Target == BuildTarget.iOS && string.IsNullOrWhiteSpace(options.IOSBuild))
                {
                    throw new InvalidDataException("请填写 iOS Build Number");
                }
            }
            if (EditorBuildSettings.scenes.FirstOrDefault(s => s.enabled)?.path != "Assets/Game/Scenes/LogoScene.unity")
                throw new InvalidOperationException("请将 LogoScene 设为首个启用的场景");
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            bool remoteCatalog = settings != null && settings.BuildRemoteCatalog;
            if (!remoteCatalog || !settings.DisableCatalogUpdateOnStartup)
            {
                throw new InvalidOperationException("请启用 Build Remote Catalog 和 Disable Catalog Update on Startup");
            }
            if (File.Exists(Path.Combine(ServerRoot, VersionFileTool.ListName(options.ResourceVersion))))
                throw new InvalidOperationException("该资源版本已存在，请递增资源版本，避免覆盖历史发布");
            if (!new HybridCLR.Editor.Installer.InstallerController().HasInstalledHybridCLR())
                throw new InvalidOperationException("请先在 HybridCLR/Installer 安装运行环境");
            if (!options.Full)
            {
                if (options.AppVersion != PlayerSettings.bundleVersion)
                    throw new InvalidOperationException("增量包不能修改应用版本");
                if (!File.Exists(options.Baseline) || File.ReadAllText(options.Baseline) != BaselineJson(options))
                    throw new InvalidOperationException("整包基线缺失，或 AOT 源码、平台、元数据已改变。请恢复对应基线或重新打整包");
            }
        }

        // 一个整包固定一份原生环境。增量用它检查平台和元数据，不能重新裁剪来模拟已发客户端。
        private static string BaselineJson(GameBuildOptions options)
        {
            var baseline = new FileManifest { version = options.AppVersion, platform = options.Platform };
            string source = "Assets/Game/Scripts/Runtime/AOT";
            var metadata = Directory.GetFiles(HybridCLRBuildTool.MetadataDstPath, "*.dll.bytes");
            if (metadata.Length == 0) throw new InvalidDataException("缺少整包 AOT 元数据");
            var files = Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories)
                .Concat(Directory.GetFiles(source, "*.asmdef", SearchOption.AllDirectories)).Concat(metadata);
            foreach (string path in files.OrderBy(p => p, StringComparer.Ordinal))
            {
                string hash = GetFileMD5(path);
                if (hash.Length == 0) throw new IOException("读取基线失败: " + path);
                baseline.files.Add(new FileData { fileName = path.Replace('\\', '/'), md5 = hash, size = new FileInfo(path).Length });
            }
            return JsonUtility.ToJson(baseline, true);
        }

        public static string Build(GameBuildOptions options)
        {
            Validate(options);
            string root = ServerRoot;
            string stage = $"Temp/HotUpdateBuild/{options.Platform}/{Guid.NewGuid():N}";
            Directory.CreateDirectory(stage);
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var oldPolicy = settings.BuildAddressablesWithPlayerBuild;
            string oldApp = PlayerSettings.bundleVersion;
            int oldAndroid = PlayerSettings.Android.bundleVersionCode;
            string oldIOS = PlayerSettings.iOS.buildNumber;
            bool success = false, prepared = false, wroteBaseline = false;
            string oldBaseline = null;
            try
            {
                // ② 安装包版本只在整包构建时改变。资源版本单独传给 Addressables。
                settings.BuildAddressablesWithPlayerBuild = AddressableAssetSettings.PlayerBuildOption.DoNotBuildWithPlayer;
                if (options.Full)
                {
                    PlayerSettings.bundleVersion = options.AppVersion;
                    if (options.Target == BuildTarget.Android) PlayerSettings.Android.bundleVersionCode = options.AndroidCode;
                    if (options.Target == BuildTarget.iOS) PlayerSettings.iOS.buildNumber = options.IOSBuild;
                }
                Progress("编译并同步 HybridCLR", 0.1f);
                HybridCLRBuildTool.Prepare(options.Full);
                Progress("构建 Addressables", 0.4f);
                BuildContent(settings, stage, options.ResourceVersion);

                // ③ 增量仍构建完整索引，发布时仅复制新文件，客户端按自己的缓存计算差异。
                Progress("检查清单和启动资源", 0.65f);
                var manifest = VersionFileTool.Generate(stage, options.Platform, options.ResourceVersion, options.AppVersion);
                if (options.Full)
                {
                    // ④ 先生成首包，再构建 Player。任何一步失败都不切换服务器入口。
                    VersionFileTool.PreparePlayer(stage, manifest);
                    prepared = true;
                    AssetDatabase.Refresh();
                    Progress("构建 Player", 0.8f);
                    BuildPlayer(options);
                    Directory.CreateDirectory(Path.GetDirectoryName(options.Baseline));
                    // 发布失败时还原同版本的旧基线，避免后续增量误用。
                    if (File.Exists(options.Baseline)) oldBaseline = File.ReadAllText(options.Baseline);
                    WriteAtomic(options.Baseline, BaselineJson(options));
                    wroteBaseline = true;
                }

                Progress("校验并写入 ServerData", 0.95f);
                string summary = VersionFileTool.Publish(stage, root, manifest);
                success = true;
                Debug.Log($"[GameBuilder] {options.Platform} {summary}\n{root}");
                return summary;
            }
            finally
            {
                settings.BuildAddressablesWithPlayerBuild = oldPolicy;
                if (!success && options.Full)
                {
                    PlayerSettings.bundleVersion = oldApp;
                    PlayerSettings.Android.bundleVersionCode = oldAndroid;
                    PlayerSettings.iOS.buildNumber = oldIOS;
                    if (wroteBaseline)
                    {
                        if (oldBaseline == null)
                        {
                            File.Delete(options.Baseline);
                        }
                        else
                        {
                            WriteAtomic(options.Baseline, oldBaseline);
                        }
                    }
                    if (prepared) RestoreBuiltIn(stage);
                }
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
                if (!Application.isBatchMode) EditorUtility.ClearProgressBar();
            }
        }

        // 临时重定向构建输出，历史 Catalog 和 Bundle 不参与本次构建。
        private static void BuildContent(AddressableAssetSettings settings, string stage, string version)
        {
            var profiles = settings.profileSettings;
            string id = settings.activeProfileId;
            string original = profiles.GetValueByName(id, AddressableAssetSettings.kRemoteBuildPath);
            string previous = settings.OverridePlayerVersion;
            try
            {
                settings.OverridePlayerVersion = version;
                profiles.SetValue(id, AddressableAssetSettings.kRemoteBuildPath, stage);
                if (ServerRoot != Path.GetFullPath(stage))
                    throw new InvalidOperationException("远端 Catalog 必须使用 Remote.BuildPath");
                AddressableAssetSettings.BuildPlayerContent(out var result);
                if (result == null || !string.IsNullOrEmpty(result.Error))
                    throw new InvalidOperationException(result?.Error ?? "Addressables 构建没有返回结果");
            }
            finally
            {
                settings.OverridePlayerVersion = previous;
                profiles.SetValue(id, AddressableAssetSettings.kRemoteBuildPath, original);
            }
        }

        private static void BuildPlayer(GameBuildOptions options)
        {
            Directory.CreateDirectory(options.Output);
            string name;
            switch (options.Target)
            {
                case BuildTarget.Android:
                    name = EditorUserBuildSettings.buildAppBundle ? "Game.aab" : "Game.apk";
                    break;
                case BuildTarget.iOS:
                    name = "Xcode";
                    break;
                default:
                    name = "Game.exe";
                    break;
            }
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                target = options.Target,
                scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray(),
                locationPathName = Path.Combine(options.Output, name),
                options = EditorUserBuildSettings.development
                    ? BuildOptions.Development | BuildOptions.AllowDebugging | BuildOptions.ConnectWithProfiler
                    : BuildOptions.None
            });
            if (report == null || report.summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException("Player 构建失败，请检查 Unity 构建日志");
        }

        private static void RestoreBuiltIn(string stage)
        {
            string prior = Path.Combine(stage, "PreviousBuiltIn");
            string target = Path.Combine(Application.streamingAssetsPath, HotUpdateConsts.BundleDirName);
            if (Directory.Exists(target)) Directory.Move(target, Path.Combine(stage, "FailedBuiltIn"));
            if (Directory.Exists(prior)) Directory.Move(prior, target);
            AssetDatabase.Refresh();
        }

        private static void Progress(string title, float value)
        {
            if (!Application.isBatchMode) EditorUtility.DisplayProgressBar("Game Builder", title, value);
            Debug.Log("[GameBuilder] " + title);
        }
    }
}
