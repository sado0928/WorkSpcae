using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HybridCLR;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Runtime.AOT
{
    // 资源引擎和代码注入只处理已经准备好的本地版本。
    internal static class HotUpdateRuntime
    {
        public static IEnumerator Activate(HotUpdateStore store, string dll)
        {
            // ① 在初始化前设置路径，编辑器直连模式保留默认定位器。
            if (store != null) Addressables.InternalIdTransformFunc = location => store.Redirect(location.InternalId);
            var init = Addressables.InitializeAsync(false);
            try
            {
                yield return init;
                if (init.Status != AsyncOperationStatus.Succeeded) throw new InvalidDataException("资源引擎初始化失败");
            }
            finally { Addressables.Release(init); }
            if (store == null) yield break;

            // ② 先确认新 Catalog 能定位 DLL 和常驻节点，再移除旧 Locator。
            var previous = new List<IResourceLocator>(Addressables.ResourceLocators);
            var catalog = Addressables.LoadContentCatalogAsync(HotUpdateStore.LocalUri(store.CatalogPath), false);
            try
            {
                yield return catalog;
                if (catalog.Status != AsyncOperationStatus.Succeeded || catalog.Result == null)
                {
                    throw new InvalidDataException("资源目录缺失或未包含启动资源");
                }
                if (!catalog.Result.Locate($"Hotfix/{dll}.bytes", typeof(TextAsset), out _)
                    || !catalog.Result.Locate(HotUpdateConsts.KeepNode, typeof(GameObject), out _))
                {
                    throw new InvalidDataException("资源目录缺失或未包含启动资源");
                }
                foreach (var locator in previous)
                    if (!ReferenceEquals(locator, catalog.Result)) Addressables.RemoveResourceLocator(locator);
            }
            finally { Addressables.Release(catalog); }
        }

        public static IEnumerator LoadCode(string dll, Action<Assembly> receive)
        {
#if UNITY_EDITOR
            // 编辑器已经加载程序集，模拟模式也不重复注入 DLL。
            receive(Assembly.Load(Path.GetFileNameWithoutExtension(dll)));
            yield break;
#else
            // ③ 先补充 AOT 泛型元数据，按地址去重并检查 HybridCLR 返回值。
            var keys = new HashSet<string>();
            foreach (var locator in Addressables.ResourceLocators)
            {
                foreach (var key in locator.Keys)
                {
                    if (!(key is string name))
                    {
                        continue;
                    }
                    if (name.StartsWith("Metadata/") && name.EndsWith(".dll.bytes"))
                    {
                        keys.Add(name);
                    }
                }
            }
            if (keys.Count == 0) throw new InvalidDataException("未找到 AOT 元数据");
            foreach (string key in keys)
            {
                yield return LoadBytes(key, bytes =>
                {
                    var result = RuntimeApi.LoadMetadataForAOTAssembly(bytes, HomologousImageMode.SuperSet);
                    if (result != LoadImageErrorCode.OK && result != LoadImageErrorCode.HOMOLOGOUS_ASSEMBLY_HAS_LOADED)
                        throw new InvalidDataException($"补充元数据失败 {key} ({result})");
                });
            }

            // ④ 保留实际加载的 Assembly，避免通过同名程序集查错入口。
            yield return LoadBytes($"Hotfix/{dll}.bytes", bytes => receive(Assembly.Load(bytes)));
#endif
        }

        private static IEnumerator LoadBytes(string key, Action<byte[]> consume)
        {
            var handle = Addressables.LoadAssetAsync<TextAsset>(key);
            try
            {
                yield return handle;
                if (handle.Status != AsyncOperationStatus.Succeeded || handle.Result == null)
                    throw new InvalidDataException($"代码资源加载失败 {key}");
                consume(handle.Result.bytes);
            }
            finally { Addressables.Release(handle); }
        }

        public static void Launch(Assembly assembly, string type, string method)
        {
            // ⑤ 入口必须是公开静态无参方法，缺失或执行异常都中止提交。
            var entry = assembly.GetType(type, true).GetMethod(method, BindingFlags.Public | BindingFlags.Static,
                null, Type.EmptyTypes, null);
            if (entry == null || entry.ReturnType != typeof(void)) throw new MissingMethodException(type, method);
            entry.Invoke(null, null);
        }
    }
}
