using System;
using System.IO;
using System.Linq;
using Game.Runtime.AOT;
using UnityEditor;
using UnityEngine;

namespace Game.Editor
{
    // 窗口仅收集参数。点击确认前不会写入 PlayerSettings。
    public class GameBuildTool : EditorWindow
    {
        private int m_Tab;
        private GameBuildOptions m_Options;
        private Vector2 m_Scroll;
        private string m_Root;
        private string m_Current;
        private string m_Previous;
        private string[] m_Versions = Array.Empty<string>();
        private string m_Message;
        private MessageType m_Level;
        private static bool m_Building;

        [MenuItem("FreamWork/Game Builder")]
        public static void ShowWindow()
        {
            GetWindow<GameBuildTool>("Game Builder").minSize = new Vector2(460, 430);
        }

        private void OnEnable() => Refresh();

        private void Refresh()
        {
            m_Options = Defaults(m_Tab == 0);
            m_Root = null;
            m_Versions = Array.Empty<string>();
            m_Current = m_Previous = null;
            try
            {
                m_Root = GameBuildPipeline.ServerRoot;
                m_Versions = VersionFileTool.Versions(m_Root).ToArray();
                m_Current = Pointer(HotUpdateConsts.VersionFileName);
                m_Previous = Pointer(HotUpdateConsts.VersionFileName + ".bak");
                if (HotUpdateUtils.TryVersion(m_Options.AppVersion, out var app))
                {
                    var latest = m_Versions.Select(Version.Parse).FirstOrDefault(v => v.Major == app.Major);
                    if (latest != null && latest >= app) m_Options.ResourceVersion = Next(latest);
                }
            }
            catch (Exception e) { Report(e); }
        }

        private string Pointer(string name)
        {
            string file = Path.Combine(m_Root, name);
            if (!File.Exists(file)) return null;
            return HotUpdateUtils.TryTag(File.ReadAllText(file).Trim(), out var v, out _) ? v : "入口格式错误";
        }

        private static string Next(Version version) => $"{version.Major}.{version.Minor}.{checked(version.Build + 1)}";

        private static GameBuildOptions Defaults(bool full) => new GameBuildOptions
        {
            Full = full, AppVersion = PlayerSettings.bundleVersion, ResourceVersion = PlayerSettings.bundleVersion,
            AndroidCode = PlayerSettings.Android.bundleVersionCode, IOSBuild = PlayerSettings.iOS.buildNumber
        };

        private void OnGUI()
        {
            if (m_Options == null || m_Options.Target != EditorUserBuildSettings.activeBuildTarget) Refresh();
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("FreamWork 构建中心", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"{m_Options.Platform}    当前资源  {m_Current ?? "未发布"}    上一版  {m_Previous ?? "无"}");
            bool editorBusy = EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
            using (new EditorGUI.DisabledScope(m_Building || editorBusy))
            {
                int tab = GUILayout.Toolbar(m_Tab, new[] { "整包", "增量热更", "版本管理" });
                if (m_Tab != tab)
                {
                    m_Tab = tab;
                    m_Message = null;
                    Refresh();
                }
                EditorGUILayout.Space();
                if (m_Tab == 2)
                {
                    DrawVersions();
                }
                else
                {
                    DrawBuild();
                }
                GUILayout.FlexibleSpace();
                if (!string.IsNullOrEmpty(m_Message)) EditorGUILayout.HelpBox(m_Message, m_Level);
                EditorGUILayout.LabelField(m_Root ?? "未配置输出目录", EditorStyles.wordWrappedMiniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("刷新")) { m_Message = null; Refresh(); }
                    using (new EditorGUI.DisabledScope(!Directory.Exists(m_Root)))
                        if (GUILayout.Button("打开 ServerData")) EditorUtility.RevealInFinder(m_Root);
                    using (new EditorGUI.DisabledScope(!Directory.Exists(m_Options.Output)))
                        if (GUILayout.Button("打开 Builds")) EditorUtility.RevealInFinder(Path.GetFullPath(m_Options.Output));
                }
            }
        }

        private void DrawBuild()
        {
            var o = m_Options;
            EditorGUILayout.HelpBox(o.Full
                ? "生成原生环境、内置资源和 Player。Player 成功后才发布本地资源。"
                : "沿用整包的 AOT 元数据，只编译 Hotfix 并重建内容。不会修改应用版本或首包。", MessageType.Info);
            using (new EditorGUI.DisabledScope(!o.Full))
                o.AppVersion = EditorGUILayout.TextField("安装包版本", o.AppVersion);
            using (new EditorGUILayout.HorizontalScope())
            {
                o.ResourceVersion = EditorGUILayout.TextField("资源版本", o.ResourceVersion);
                if (GUILayout.Button("Patch +1", GUILayout.Width(84)) && HotUpdateUtils.TryVersion(o.ResourceVersion, out var v))
                    o.ResourceVersion = Next(v);
            }
            if (o.Full && o.Target == BuildTarget.Android)
                o.AndroidCode = EditorGUILayout.IntField("Android Version Code", o.AndroidCode);
            if (o.Full && o.Target == BuildTarget.iOS)
                o.IOSBuild = EditorGUILayout.TextField("iOS Build Number", o.IOSBuild);
            EditorGUILayout.LabelField("最低兼容安装包", o.AppVersion);
            if (!o.Full)
                EditorGUILayout.LabelField("整包基线", File.Exists(o.Baseline) ? "已找到，构建前将校验" : "缺失，请恢复对应基线或先打整包");
            EditorGUILayout.Space();
            if (GUILayout.Button("检查构建条件")) Run(() => { GameBuildPipeline.Validate(o); return "构建条件检查通过"; });
            string action = o.Full ? "构建整包" : "构建增量";
            if (GUILayout.Button(action, GUILayout.Height(38)) && EditorUtility.DisplayDialog(action,
                $"{o.Platform}  安装包 {o.AppVersion}  资源 {o.ResourceVersion}\n成功后切换本地 ServerData 版本。", "开始", "取消"))
            {
                m_Building = true;
                EditorApplication.delayCall += () =>
                {
                    try { Run(() => GameBuildPipeline.Build(o)); }
                    finally
                    {
                        m_Building = false;
                        if (this)
                        {
                            Refresh();
                            Repaint();
                        }
                    }
                };
            }
        }

        private void DrawVersions()
        {
            EditorGUILayout.HelpBox("仅操作本地 ServerData。切换前完整校验，清理保留当前版、上一版和共享资源。", MessageType.Info);
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            foreach (string v in m_Versions)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    string label = v;
                    if (v == m_Current)
                    {
                        label += "  当前";
                    }
                    else if (v == m_Previous)
                    {
                        label += "  上一版";
                    }
                    GUILayout.Label(label);
                    if (GUILayout.Button("校验", GUILayout.Width(60))) Run(() => Verify(v));
                    using (new EditorGUI.DisabledScope(v == m_Current))
                        if (GUILayout.Button("切换", GUILayout.Width(60)) && Confirm("切换到", v))
                            Run(() => { VersionFileTool.Activate(m_Root, v, m_Options.Platform); return "已切换到 " + v; });
                    using (new EditorGUI.DisabledScope(v == m_Current || v == m_Previous))
                        if (GUILayout.Button("清理", GUILayout.Width(60)) && Confirm("删除清单和独占资源", v))
                            Run(() => $"已清理 {v} 的 {VersionFileTool.Remove(m_Root, v)} 个独占文件");
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private bool Confirm(string action, string version) =>
            EditorUtility.DisplayDialog("版本管理", $"{m_Options.Platform}  {action} {version}？\n{m_Root}", "确定", "取消");

        private string Verify(string version)
        {
            string hash = null;
            if (version == m_Current && !HotUpdateUtils.TryTag(VersionFileTool.Current(m_Root), out _, out hash))
                throw new InvalidDataException("当前版本入口无效");
            var m = VersionFileTool.Verify(m_Root, version, hash);
            return $"{version} 校验通过，共 {m.files.Count} 项 / {HotUpdateUtils.FormatBytes(m.files.Sum(f => f.size))}";
        }

        private void Run(Func<string> action)
        {
            try
            {
                m_Message = action();
                m_Level = MessageType.Info;
                if (m_Tab == 2)
                {
                    Refresh();
                }
            }
            catch (Exception e) { Report(e); }
        }

        private void Report(Exception e)
        {
            m_Message = e.Message;
            m_Level = MessageType.Error;
            Debug.LogException(e);
        }

        // CI 沿用原整包入口。命令行请使用 -buildTarget 指定目标平台。
        public static void BuildAndroid() => BuildFromArgs(BuildTarget.Android, true);
        public static void BuildWindows() => BuildFromArgs(BuildTarget.StandaloneWindows64, true);
        public static void BuildIncremental() => BuildFromArgs(EditorUserBuildSettings.activeBuildTarget, false);

        private static void BuildFromArgs(BuildTarget target, bool full)
        {
            var o = Defaults(full);
            o.Target = target;
            string[] args = Environment.GetCommandLineArgs();
            string Arg(string key, string fallback)
            {
                int i = Array.IndexOf(args, key);
                if (i < 0) return fallback;
                if (i + 1 == args.Length || args[i + 1].StartsWith("-")) throw new ArgumentException("缺少参数 " + key);
                return args[i + 1];
            }
            o.AppVersion = Arg("-bundleVersion", o.AppVersion);
            o.ResourceVersion = Arg("-resourceVersion", full ? o.AppVersion : null);
            o.AndroidCode = int.Parse(Arg("-androidVersionCode", o.AndroidCode.ToString()));
            o.IOSBuild = Arg("-iosBuildNumber", o.IOSBuild);
            GameBuildPipeline.Build(o);
        }
    }
}
