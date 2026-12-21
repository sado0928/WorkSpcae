# 热更新模块使用与排查

## 先跑通一次更新

1. Unity 打开 `FreamWork → Game Builder`。确认目标平台、`LogoScene` 为第一个启用场景，HybridCLR 已安装。项目使用 JSON Catalog、Remote.BuildPath、Remote.LoadPath 和 Disable Catalog Update on Startup。
2. 检查 LogoScene 上的 `HotUpdateMgr.serverRoot`。本机示例为 `http://localhost:8888/`，根目录映射到 `ServerData`。客户端会追加平台名。手机上的 localhost 指手机自身，真机需要可访问的服务器地址。生产环境应使用 HTTPS。
3. 首次采用新版引导代码时打一次整包。已有 1.0.0 资源且本地学习用的安装包仍为 1.0.0 时，可以选择应用 1.0.0、资源 1.0.1。对外分发新原生能力时应同时提高应用版本，不兼容的整包提升主版本并隔离旧渠道。
4. 点击“检查构建条件”，再点“构建整包”。成功后在“版本管理”校验当前版。启动生成的 Player，第一次需要联网。出现主界面后关闭客户端。
5. 只改一个 Hotfix 日志或一个 UI，在“增量热更”选择下一个未使用的资源版本，如 1.0.2。应用版本保持 1.0.0。用第 4 步生成的 Player 重启，确认资源版本和日志变化。
6. 在“版本管理”切换回 1.0.1，再次冷启动。断开服务器再启动，验证已提交的版本可以离线运行。

窗口操作本机文件，不上传 CDN。如果 IIS 正在直接托管 ServerData，切换本地入口会立刻影响访问这个目录的客户端。

## 代码地图

| 入口 | 责任 |
|---|---|
| `Editor/GameBuildTool.cs` | 设置、确认、版本列表、命令行入口 |
| `Editor/GameBuildPipeline.cs` | 前置检查、整包基线、临时构建目录、Player、发布顺序 |
| `Editor/HybridCLRBuildTool.cs` | 编译 DLL，整包生成裁剪保护、桥接和补充元数据 |
| `Editor/AddressableAutoGroupTool.cs` | 根据 ResBundle 和 ResBuildIn 生成分组及地址 |
| `Editor/VersionFileTool.cs` | 生成、校验、发布、切换和清理本地版本 |
| `Runtime/AOT/HotUpdateMgr/HotUpdateDefine.cs` | 共享协议、路径常量、版本和文件校验 |
| `HotUpdateMgr.cs` | BootSequence 串联启动步骤，显示进度及失败原因 |
| `HotUpdateStore.cs` | 本地快照、缓存寻址、离线选择、版本提交 |
| `HotUpdateDownload.cs` | 检查实际文件、计算差异、下载和重试 |
| `HotUpdateRuntime.cs` | Addressables 初始化、Catalog 切换、元数据补充、程序集和入口 |
| `Runtime/Hotfix/GameEntry.cs` | 实例化常驻节点 KeepNode，失败向引导层报告 |

## 三个版本字段

- **应用版本**由已安装 Player 的 `Application.version` 决定。沙盒里保存的资源版本不能描述原生能力。
- **资源版本**标识一套发布内容，决定 `catalog_版本.json` 和 `filelist_版本.json` 的名称。构建中临时覆盖 Addressables 的 PlayerVersion，结束恢复原配置。历史版本号不可复用，回滚用“切换”。
- **最低兼容应用版本**自动取对应整包的应用版本。客户端只接受相同主版本、平台匹配且安装版本不低于下限的内容。旧清单没有新字段时沿用主版本检查，旧客户端本身不会执行新增检查。

保留原入口 `version.txt`，内容是 `资源版本_完整清单的32位MD5`。客户端从入口推导文件名，校验完整清单的 UTF-8 原文，再检查版本、平台、文件名、长度、摘要及 Catalog 对。首包只内置精简清单，因此不能直接拿远端摘要校验首包清单。Catalog 的 .hash 由 Addressables 生成，与 filelist 的 MD5 各有用途。

## 打包与发布

### 整包

1. 编译 Hotfix，收集程序集引用，生成项目 link.xml。按项目锁定的 HybridCLR 8.9.0 流程生成 IL2CPP 定义、裁剪保护、裁剪后 AOT 程序集、桥接和泛型引用。
2. 复制热更 DLL 到 ResBundle/Hotfix，补充元数据到 ResBuildIn/Metadata。自动分组后，地址使用相对路径，例如 Prefabs/KeepNode.prefab。
3. 将 Remote.BuildPath 临时指向独立暂存目录。按指定资源版本生成 Catalog 和 Bundle，最后恢复 Profile 设置。解析对应版本的 Catalog，缺少启动资源、重名 Bundle 或缺文件就失败。
4. 将 Catalog、配套 .hash 和内置 Bundle 放入 StreamingAssets/Bundles，生成精简清单。再构建 Player，避免首包携带上一个版本的数据。
5. 生成 `Builds/<平台>/Baselines/<应用版本>.json`。归档时连同实际安装包、对应源码、元数据、版本清单和 ServerData 一起保留。Builds 默认不进 Git，在其他机器构建增量时需恢复对应基线。
6. 复制新增资源并校验，写入完整清单，最后替换 version.txt。手工上传 CDN 同样先上传 Bundle 和 Catalog 对，再传清单并验证可取，最后更新入口。不可直接把临时目录作为更新服务器。

### 增量

1. 检查当前平台、应用版本、AOT 源码、程序集定义和元数据快照。变更原生 SDK、裁剪策略、引擎、桥接或不兼容的 AOT 能力，需要新整包。基线不能证明所有新增 API 均可用，发布前仍需旧 Player 实测。
2. 只编译并复制 Hotfix DLL，重新分组和构建内容。沿用整包元数据，不生成 Player，不改首包。此项目使用完整 Catalog 加文件差异下载，未调用 Addressables 的 Content Update Build。
3. 对比目标目录，存在且校验一致的文件复用，同名不同内容会拒绝覆盖。发布统计表示本机 ServerData 新增的文件大小，客户端还会复用首包和自己的缓存。
4. 版本管理提供校验、切换、清理。当前版及上一个入口受保护。清理只移除目标清单独占的文件，保留共享文件和不属于清单的文件。跨主版本回退前应检查安装包兼容性。

## 客户端如何从下载走到游戏

1. **读取本地信息**。首包位于 StreamingAssets/Bundles，Android 包内文本由 UnityWebRequest 读取。包外使用 persistentDataPath/Bundles，编辑器使用 EditorDev/<平台>/Bundles。
2. **选版本**。版本请求超时为 5 秒。拿不到入口时尝试当前版本、上一版本和完整首包。当前项目默认首包缺少热更 DLL 和启动资源，未成功更新过时会提示联网。明确收到非法或不兼容的版本时停止启动。
3. **计算差异**。相同摘要复用本地完整清单，按文件校验大小和 MD5。优先内置资源，再查 Cache 和旧沙盒平铺文件。Android 包内文件依据随包清单判断，包外文件按实际内容校验。
4. **准备候选版本**。目录 `Releases/<清单摘要>/` 存清单、Catalog 和 .hash。共享文件放在 `Cache/<文件摘要>.bundle`。逐个下载到 .tmp，默认最多 3 次、每次 60 秒，可在 Inspector 调整。已完整下载的临时文件可复用，残缺文件重下。全部通过后移动到候选路径。
5. **激活索引**。重定向只命中这批资源，避免旧缓存覆盖新文件。初始化 Addressables，显式加载候选 Catalog，确认可定位热更 DLL 和 KeepNode，随后移除旧定位器。
6. **加载代码**。正式包按地址去重补充 AOT 元数据，检查 HybridCLR 返回值。加载 DLL 的字节并保留实际 Assembly。临时 TextAsset 句柄在消费后释放。编辑器模拟只测资源流程，使用已编译程序集。
7. **提交**。反射调用公开静态无参的 GameEntry.StartGame。KeepNode 创建成功且入口返回后才替换本地 version.txt，旧入口留在 version.txt.bak。此时还未等到主界面异步加载完成。已加载的 DLL 出错时要重启进程，线上坏版本需要发布端切回已验证的版本。

## 每次发布前的验收

在隔离的测试服务器用同一份安装包冷启动。只修改一处 Hotfix 日志，方便区分实际运行的代码。记录服务端请求和客户端 `[Boot]` 日志。

| 操作 | 预期结果 |
|---|---|
| 空缓存断网启动，再联网启动 | 先提示联网，再进入游戏并生成本地 version.txt |
| 用整包运行增量，连续让一个新 Bundle 返回 503 | 默认重试至第 3 次后停止，旧入口不变。断网重启仍能运行旧版本 |
| 下载中途关闭，重新启动 | 校验通过的 .tmp 可复用，未完成的文件重新下载 |
| 模拟磁盘写入失败 | 显示失败原因，不能写入新入口。释放空间再重启 |
| 恢复网络，重启两次 | 首次运行新日志，第二次只请求 version.txt，显示待补齐 0 个文件 |
| 破坏当前版本独占的 Catalog 再断网启动 | 使用完好的上一版，联网重启仅补齐损坏文件 |
| 在版本管理切回旧版再切回新版 | 两次冷启动分别运行对应代码，共享且完好的文件不重复下载 |

## 排查顺序

| 现象 | 先检查 |
|---|---|
| 构建找不到基线 | Builds 目录是否恢复、当前平台和应用版本是否正确，AOT 及元数据是否变动 |
| 找不到 Catalog | 确认启用远端 JSON Catalog、Profile 和资源版本，检查对应的 .json 与 .hash |
| 首次启动提示联网 | 访问服务器根地址加平台名和 /version.txt，检查端口、路径及 HTTP 响应 |
| 清单校验失败 | 检查入口所指清单是否为同一批次，是否被网关改动换行或返回了错误页 |
| 资源下载失败 | 检查日志中的具体文件、服务器静态文件映射、设备存储与权限 |
| 编辑器正常但正式包失败 | 检查 AOT 返回码、热更 DLL 对应版本、裁剪和桥接、启动资源与详细 Player 日志 |

## 命令行

使用 Unity 的 -batchmode -quit -projectPath 和 -buildTarget 参数，在同一工作目录、同一平台运行。失败通过异常反馈给 CI。

~~~text
-buildTarget Win64 -executeMethod Game.Editor.GameBuildTool.BuildWindows -bundleVersion 1.0.0 -resourceVersion 1.0.1
-buildTarget Win64 -executeMethod Game.Editor.GameBuildTool.BuildIncremental -resourceVersion 1.0.2
-buildTarget Android -executeMethod Game.Editor.GameBuildTool.BuildAndroid -bundleVersion 1.0.0 -resourceVersion 1.0.1 -androidVersionCode 1
~~~

## 使用边界

- MD5 检测文件损坏，不能验证发布者。公网分发动态代码前还要配置 HTTPS、签名清单与可信公钥，并按目标渠道核查动态代码规定。
- 本实现采用串行下载、文件级重试与校验。单个大文件的同步哈希仍有成本。未实现分段续传、客户端自动删除历史缓存或主界面崩溃后的自动降版。
- 版本切换通过同目录临时文件替换完成。保留旧资源降低中断影响，不承诺所有设备发生突然断电时具备数据库级持久性。
