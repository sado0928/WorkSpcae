using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
using static Game.Runtime.AOT.HotUpdateUtils;

namespace Game.Runtime.AOT
{
    // 下载器只负责补齐候选文件，不改当前版本。
    internal sealed class HotUpdateDownload
    {
        private readonly string m_Url;
        private readonly Action<float, string, bool> m_Progress;
        private readonly int m_Attempts;
        private readonly int m_Timeout;

        public HotUpdateDownload(string url, Action<float, string, bool> progress, int attempts, int timeout)
        {
            m_Url = url;
            m_Progress = progress;
            m_Attempts = Math.Max(1, attempts);
            m_Timeout = Math.Max(1, timeout);
        }

        // 版本请求短超时，避免断网时长时间等待。清单必须保留原文。
        public IEnumerator GetText(string url, Action<string> receive, bool local = false)
        {
            if (local && !url.Contains("://"))
            {
                receive(File.Exists(url) ? File.ReadAllText(url) : null);
                yield break;
            }
            using var request = UnityWebRequest.Get(url.Replace('\\', '/'));
            request.timeout = 5;
            yield return request.SendWebRequest();
            receive(request.result == UnityWebRequest.Result.Success ? request.downloadHandler.text : null);
        }

        public IEnumerator Sync(HotUpdateStore store)
        {
            // ① 逐文件校验，多个名字指向同一内容时只下载一次。
            m_Progress(0, "正在检查本地资源…", false);
            var files = new List<FileData>();
            var missing = new HashSet<string>();
            long total = 0;
            int count = 0;
            foreach (var file in store.Manifest.files)
            {
                if (!store.TryResolve(file))
                {
                    store.RegisterDownload(file);
                    if (missing.Add(store.Destination(file)))
                    {
                        files.Add(file);
                        total = checked(total + file.size);
                    }
                }
                if (++count % 32 == 0 || file.size >= 1024 * 1024) yield return null;
            }
            Debug.Log($"[Boot] 待补齐 {files.Count} 个文件，共 {FormatBytes(total)}");

            // ② 下载到同目录的 .tmp。重启时复用已校验通过的临时文件。
            long finished = 0;
            foreach (var file in files)
            {
                string temp = store.Destination(file) + ".tmp";
                bool valid = Matches(temp, file);
                for (int attempt = 1; !valid && attempt <= m_Attempts; attempt++)
                {
                    if (attempt > 1) yield return new WaitForSecondsRealtime(attempt - 1);
                    if (File.Exists(temp)) File.Delete(temp);
                    using (var request = new UnityWebRequest(m_Url + UnityWebRequest.EscapeURL(file.fileName), "GET"))
                    {
                        request.timeout = m_Timeout;
                        request.downloadHandler = new DownloadHandlerFile(temp);
                        var operation = request.SendWebRequest();
                        while (!operation.isDone)
                        {
                            long bytes = finished + Math.Min((long)request.downloadedBytes, file.size);
                            m_Progress((float)bytes / total,
                                $"下载中 ({attempt}/{m_Attempts})  {FormatBytes(bytes)} / {FormatBytes(total)}", true);
                            yield return null;
                        }
                        valid = request.result == UnityWebRequest.Result.Success;
                        if (!valid) Debug.LogWarning($"[Boot] {file.fileName} 下载失败: {request.error}");
                    }
                    // 等下载句柄释放后再打开文件，避免 Windows 文件占用。
                    valid = valid && Matches(temp, file);
                    if (!valid) Debug.LogWarning($"[Boot] {file.fileName} 未通过校验 ({attempt}/{m_Attempts})");
                }
                if (!valid) throw new InvalidDataException($"下载或校验失败，请检查网络和存储空间后重启\n{file.fileName}");
                finished += file.size;
                m_Progress((float)finished / total, "已校验 " + FormatBytes(finished), true);
            }

            // ③ 整批校验成功后落盘，旧版仍引用原来的文件。
            foreach (var file in files) CommitFile(store.Destination(file));
        }
    }
}
