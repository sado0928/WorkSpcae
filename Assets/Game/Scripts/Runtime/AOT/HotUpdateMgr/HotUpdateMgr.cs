using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TMPro;
using UnityEngine;
using static Game.Runtime.AOT.HotUpdateConsts;
using static Game.Runtime.AOT.HotUpdateUtils;
using UnityEngine.UI;

namespace Game.Runtime.AOT
{
    // ===================================================================================
    // 启动流程入口。下载、存储和运行时注入分别独立。
    // ===================================================================================
    public class HotUpdateMgr : MonoBehaviour
    {
        #region 外部接口 - Inspector 配置

        [Header("UI 引用")] public Slider progressSlider;
        public TextMeshProUGUI infoText;
        public TextMeshProUGUI versionText;

        [Header("配置")] public string serverRoot = "http://localhost:8888/";
        public string hotfixAssemblyName = "Game.Runtime.Hotfix.dll";
        public string gameEntryName = "Game.Runtime.Hotfix.GameEntry";
        public string gameEntryStartFuncName = "StartGame";

        [Tooltip("执行包内外扫描、真实下载和 Catalog 加载。需先构建资源，并使用 Addressables 的 Use Existing Build 模式。")]
        public bool simulateHotUpdateInEditor = false;

        [Header("下载策略")]
        [Min(1)] public int maxAttempts = 3;
        [Min(1)] public int fileTimeout = 60;

        #endregion

        #region 字段与属性

        private bool UseHotUpdate => !Application.isEditor || simulateHotUpdateInEditor;

        private string PlatformName =>
#if UNITY_ANDROID
            "Android";
#elif UNITY_IOS
            "iOS";
#else
            "StandaloneWindows64";
#endif

        private string RemoteUrl => $"{serverRoot.TrimEnd('/')}/{PlatformName}/";
        private string InnerPath => Path.Combine(Application.streamingAssetsPath, BundleDirName);
        private string OuterPath =>
#if UNITY_EDITOR
            Path.Combine(Application.persistentDataPath, "EditorDev", PlatformName, BundleDirName);
#else
            Path.Combine(Application.persistentDataPath, BundleDirName);
#endif
        private HotUpdateStore m_Store;
        private HotUpdateDownload m_Download;
        private bool m_Online;

        #endregion

        #region 生命周期

        private void Start()
        {
            InitializeUI();
            StartCoroutine(Run(BootSequence()));
        }

        #endregion

        #region 内部接口 - 版本与启动

        // 按扫描、选版、同步、激活和启动的顺序执行，入口成功返回后提交版本。
        private IEnumerator BootSequence()
        {
            if (UseHotUpdate)
            {
                // ① 建立内置资源快照。包外内容按选定清单逐个校验。
                m_Store = new HotUpdateStore(OuterPath, InnerPath, PlatformName, Application.version);
                m_Download = new HotUpdateDownload(RemoteUrl, UpdateUI, maxAttempts, fileTimeout);
                yield return ScanLocalAssets();

                // ② 选择可用版本。未拿到远端版本时只允许使用完整的本地版本。
                yield return SelectRelease();

                // ③ 下载候选文件。此时磁盘上的正式版本保持不变。
                if (m_Online) yield return m_Download.Sync(m_Store);
                Debug.Log($"[Boot] {PlatformName} 资源 {m_Store.SelectedTag} 在线={m_Online}");
            }

            // ④ 激活索引。先重定向 Bundle，再初始化 Addressables。
            UpdateUI(0, "正在激活资源目录…");
            yield return HotUpdateRuntime.Activate(m_Store, hotfixAssemblyName);

            // ⑤ 加载代码集。正式包先注入元数据，再加载主 DLL。
            UpdateUI(0, "正在加载代码集…");
            Assembly hotfix = null;
            yield return HotUpdateRuntime.LoadCode(hotfixAssemblyName, assembly => hotfix = assembly);

            // ⑥ 移交控制权。StartGame 成功返回才提交版本，失败后重启可恢复。
            UpdateUI(1, "正在启动游戏…");
            HotUpdateRuntime.Launch(hotfix, gameEntryName, gameEntryStartFuncName);
            if (m_Online) m_Store.Commit();
            if (m_Store != null) ShowVersion(m_Store.SelectedTag);
        }

        // 用包内清单和版本信息建立本地资源快照。
        private IEnumerator ScanLocalAssets()
        {
            UpdateUI(0, "正在分析本地资源…");
            string json = null, tag = null;
            yield return m_Download.GetText(Path.Combine(InnerPath, FileListName), value => json = value, true);
            yield return m_Download.GetText(Path.Combine(InnerPath, VersionFileName), value => tag = value?.Trim(), true);
            m_Store.Scan(json, tag);
            ShowVersion(m_Store.ActiveTag ?? tag);
        }

        // 在线时检查安装包兼容性和清单摘要，离线时只选择完整的本地版本。
        private IEnumerator SelectRelease()
        {
            UpdateUI(0, "正在检查版本…");
            string tag = null;
            yield return m_Download.GetText(RemoteUrl + VersionFileName, text => tag = text?.Trim());
            if (tag == null)
            {
                if (!m_Store.SelectOffline()) throw new InvalidDataException("首次启动或本地资源不完整，请联网后重启");
                yield break;
            }

            // 强制更新只比较真实安装包。覆盖安装后，旧沙盒版本不代表当前原生能力。
            if (!TryTag(tag, out var version, out var digest) || !TryVersion(Application.version, out var app))
                throw new InvalidDataException("版本号或清单摘要格式错误");
            var resource = Version.Parse(version);
            if (resource.Major != app.Major)
                throw new InvalidDataException(resource.Major > app.Major ? "请下载安装最新客户端" : "资源版本与安装包不兼容");

            // 清单原文不能 Trim。摘要命中时可复用清单，实际文件仍需检查。
            string json = null;
            var manifest = m_Store.FindManifest(tag);
            if (manifest == null)
            {
                string url = RemoteUrl + string.Format(RemoteFileListName, version);
                yield return m_Download.GetText(url, text => json = text);
                manifest = ParseManifest(json, version, digest);
                if (manifest == null) throw new InvalidDataException("清单下载或校验失败，请稍后重试");
            }
            if (!Compatible(manifest, PlatformName, Application.version))
                throw new InvalidDataException($"资源平台不匹配或客户端版本过低，最低版本 {manifest.minAppVersion}");
            m_Store.Prepare(tag, manifest, json);
            m_Online = true;
        }

        // 只展开本模块的协程。Unity 的请求和 Addressables 句柄仍交给引擎等待。
        // 子流程异常统一终止启动，并释放所有仍在使用的请求和句柄。
        private IEnumerator Run(IEnumerator step)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(step);
            try
            {
                while (stack.Count > 0)
                {
                    step = stack.Peek();
                    bool next;
                    try { next = step.MoveNext(); }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                        string message;
                        if (e is InvalidDataException)
                        {
                            message = e.Message;
                        }
                        else if (e is IOException || e is UnauthorizedAccessException)
                        {
                            message = "资源读写失败，请检查存储空间和权限后重启";
                        }
                        else
                        {
                            message = "游戏启动失败，请检查日志后重启";
                        }
                        UpdateUI(0, message);
                        yield break;
                    }
                    if (!next)
                    {
                        (stack.Pop() as IDisposable)?.Dispose();
                    }
                    else if (step.Current is IEnumerator child && child.GetType().Assembly == typeof(HotUpdateMgr).Assembly)
                    {
                        stack.Push(child);
                    }
                    else
                    {
                        yield return step.Current;
                    }
                }
            }
            finally
            {
                while (stack.Count > 0) (stack.Pop() as IDisposable)?.Dispose();
            }
        }

        #endregion

        #region 内部接口 - 启动界面

        // 更新启动提示，仅在需要展示进度时显示进度条。
        private void UpdateUI(float progress, string msg, bool showSlider = false)
        {
            if (progressSlider)
            {
                progressSlider.gameObject.SetActive(showSlider);
                progressSlider.value = progress;
            }

            if (infoText) infoText.text = msg;
        }

        // 优先使用 Inspector 引用，缺失时按场景节点名称查找。
        private void InitializeUI()
        {
            if (!progressSlider) progressSlider = GameObject.Find("Progress_Slider")?.GetComponent<Slider>();
            if (!infoText) infoText = GameObject.Find("Loading_Info_Text")?.GetComponent<TextMeshProUGUI>();
            if (progressSlider) progressSlider.gameObject.SetActive(false);
            if (!versionText) versionText = GameObject.Find("Version_Text")?.GetComponent<TextMeshProUGUI>();
            if (versionText) versionText.gameObject.SetActive(false);
        }

        private void ShowVersion(string tag)
        {
            if (!versionText) return;
            // 只取 MD5 的后六位，便于定位同版本的不同构建。
            string res = TryTag(tag, out var version, out var hash) ? $"{version}_{hash.Substring(26)}" : "—";
            versionText.text = $"App:v{Application.version}  Res:{res}";
            versionText.gameObject.SetActive(true);
        }

        #endregion
    }
}
