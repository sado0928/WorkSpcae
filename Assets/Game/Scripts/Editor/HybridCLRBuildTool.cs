using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Game.Runtime.AOT;
using HybridCLR.Editor.Commands;
using UnityEditor;
using UnityEngine;

namespace Game.Editor
{
    public class HybridCLRBuildTool
    {
        // 配置路径
        public static string HotfixDllSrcDir => HybridCLR.Editor.SettingsUtil.GetHotUpdateDllsOutputDirByTarget(EditorUserBuildSettings.activeBuildTarget);
        public static string AotDllSrcDir => HybridCLR.Editor.SettingsUtil.GetAssembliesPostIl2CppStripDir(EditorUserBuildSettings.activeBuildTarget);
        
        public const string ResBundlePath = HotUpdateConsts.ResBundlePath;
        public const string ResBuildInPath = HotUpdateConsts.ResBuildInPath;
        public const string HotfixDstPath = ResBundlePath + "/Hotfix";
        public const string MetadataDstPath = ResBuildInPath + "/Metadata";

        /// <summary>
        /// 一键同步：包含编译、生成裁剪保护、同步元数据全流程
        /// </summary>
        [MenuItem("FreamWork/HyBridCLR/CopyDllsToAddressables")]
        public static void CopyDllsToAddressables()
        {
            Prepare(true);
        }

        // 两种构建都只编译一次 Hotfix，只有新 Player 需要生成原生代码。
        public static void Prepare(bool full)
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            if (!new HybridCLR.Editor.Installer.InstallerController().HasInstalledHybridCLR())
                throw new InvalidOperationException("请先在 HybridCLR/Installer 安装运行环境");

            // 1. 编译后再读取引用，避免使用上一版 DLL 的依赖。
            string dll = Path.Combine(HotfixDllSrcDir, HotUpdateConsts.HotfixDll);
            // 编译器没有返回构建结果，移开旧产物，避免失败时把旧 DLL 当作新代码。
            if (File.Exists(dll)) File.Move(dll, FileUtil.GetUniqueTempPathInProject());
            CompileDllCommand.CompileDll(target);
            if (!File.Exists(dll) || new FileInfo(dll).Length == 0)
                throw new FileNotFoundException("缺少热更程序集", dll);

            if (full)
            {
                // 2. 按 HybridCLR 8.9 的 GenerateAll 顺序，在裁剪前加入项目保护规则。
                BuildProjectLinkXml();
                AssetDatabase.Refresh();
                Il2CppDefGeneratorCommand.GenerateIl2CppDef();
                LinkGeneratorCommand.GenerateLinkXml(target);
                StripAOTDllCommand.GenerateStripedAOTDlls(target);
                MethodBridgeGeneratorCommand.GenerateMethodBridgeAndReversePInvokeWrapper(target);
                AOTReferenceGeneratorCommand.GenerateAOTGenericReference(target);

                // 3. 只用目标平台实际裁剪后的程序集补充元数据。
                Directory.CreateDirectory(MetadataDstPath);
                var required = GetAotMetadataList();
                foreach (string name in required)
                {
                    string source = Path.Combine(AotDllSrcDir, name);
                    if (!File.Exists(source)) throw new FileNotFoundException("缺少裁剪后的 AOT 程序集", source);
                    File.Copy(source, Path.Combine(MetadataDstPath, name + ".bytes"), true);
                }
                // 避免把上个平台或已移除模块的元数据打入本次 Catalog。
                foreach (string path in Directory.GetFiles(MetadataDstPath, "*.dll.bytes"))
                    if (!required.Contains(Path.GetFileNameWithoutExtension(path)))
                        throw new InvalidDataException($"发现非当前平台的历史元数据，请移出 Metadata 后重试: {path}");
            }

            // 4. 复制到资源目录，刷新后才有 GUID 可供 Addressables 分组。
            Directory.CreateDirectory(HotfixDstPath);
            File.Copy(dll, Path.Combine(HotfixDstPath, HotUpdateConsts.HotfixDll + ".bytes"), true);
            AssetDatabase.Refresh();
            AddressableAutoGroupTool.AutoGroup();
        }

        /// <summary>
        /// 自动化生成裁剪保护文件 (link.xml) - 稳定版
        /// 解决 ParallelQuery 等核心库成员被过度裁剪导致的打包链接错误
        /// </summary>
        public static void BuildProjectLinkXml()
        {
            string hotfixDllPath = Path.Combine(HotfixDllSrcDir, "Game.Runtime.Hotfix.dll");
            HashSet<string> referencedAssemblies = new HashSet<string>();

            if (File.Exists(hotfixDllPath))
            {
                try
                {
                    byte[] dllData = File.ReadAllBytes(hotfixDllPath);
                    Assembly hotfixAss = Assembly.Load(dllData);
                    foreach (var refAssName in hotfixAss.GetReferencedAssemblies())
                    {
                        referencedAssemblies.Add(refAssName.Name);
                    }
                }
                catch (Exception e) { throw new InvalidDataException("无法读取热更程序集依赖", e); }
            }

            // 核心白名单列表：这些程序集必须使用 preserve="all" 保护，以防打包失败
            string[] forceFullPreserve = { 
                "mscorlib", 
                "System", 
                "System.Core", 
                "UnityEngine.CoreModule",
            };

            List<string> lines = new List<string> { "<?xml version=\"1.0\" encoding=\"utf-8\"?>", "<linker>" };

            // 对核心模块执行全量保护
            foreach (var ass in forceFullPreserve)
            {
                lines.Add($"  <assembly fullname=\"{ass}\" preserve=\"all\" />");
            }

            // 保护其他热更引用的模块
            foreach (var ass in referencedAssemblies.OrderBy(s => s))
            {
                if (forceFullPreserve.Contains(ass)) continue;
                lines.Add($"  <assembly fullname=\"{ass}\" preserve=\"all\" />");
            }

            lines.Add("</linker>");

            string linkXmlPath = Path.Combine(Application.dataPath, "link.xml");
            File.WriteAllLines(linkXmlPath, lines);
            Debug.Log($"[HybridCLR] link.xml 已修正生成: {linkXmlPath}");
        }

        /// <summary>
        /// 自动化获取需要补充元数据的 DLL 列表
        /// </summary>
        private static List<string> GetAotMetadataList()
        {
            HashSet<string> aotDlls = new HashSet<string>();
            
            // 基础必选
            aotDlls.Add("mscorlib.dll");
            aotDlls.Add("System.dll");
            aotDlls.Add("System.Core.dll");
            aotDlls.Add("UnityEngine.CoreModule.dll");
            
            // 识别热更直接依赖
            string hotfixDllPath = Path.Combine(HotfixDllSrcDir, "Game.Runtime.Hotfix.dll");
            if (File.Exists(hotfixDllPath))
            {
                try
                {
                    byte[] dllData = File.ReadAllBytes(hotfixDllPath);
                    Assembly hotfixAss = Assembly.Load(dllData);
                    foreach (var refAssName in hotfixAss.GetReferencedAssemblies())
                    {
                        string dllName = refAssName.Name + ".dll";
                        if (File.Exists(Path.Combine(AotDllSrcDir, dllName))) aotDlls.Add(dllName);
                    }
                }
                catch (Exception e) { throw new InvalidDataException("无法收集 AOT 元数据", e); }
            }

            // 扫描辅助生成的配置文件 (补充间接泛型引用)
            string refFile = Path.Combine(Application.dataPath, "HybridCLRGenerate/AOTGenericReferences.cs");
            if (File.Exists(refFile))
            {
                try
                {
                    string content = File.ReadAllText(refFile);
                    var matches = System.Text.RegularExpressions.Regex.Matches(content, @"""([\w\.]+\.dll)""");
                    foreach (System.Text.RegularExpressions.Match match in matches) aotDlls.Add(match.Groups[1].Value);
                }
                catch (Exception e) { throw new InvalidDataException("无法收集 AOT 元数据", e); }
            }

            return aotDlls.ToList();
        }
    }
}
