# ResMgr 资源管理

## 按域缓存 Prefab

主菜单、图鉴、设置属于 `Global`，进入战斗后仍可复用。离开 `Level1` 时，先关闭界面、清理该域的池对象，再清理该域的 Prefab。过渡场景不会清空全局缓存。

缓存键由资源域、完整地址和 UI Key 组成。普通域内加载的 UI Key 为空。UI 可以单独超时卸载，因此即使与对象池使用同一个地址，也各自向 Addressables 申请一次引用。同一条目上的并发请求共用一次加载。条目清理后，晚到的回调不能覆盖新条目。

- `LoadPrefab` 和 `LoadPrefabAsync` 返回资源模板。调用方用 `Instantiate` 创建实例，用 `Destroy` 销毁实例。
- 普通 Prefab 随域释放，业务层无法按路径提前卸载池对象仍在使用的模板。`UIMgr` 只卸载自己持有的 UI 条目。
- 切换场景请调用 `ProcedureMgr.ChangeState`。场景加载成功后再切换资源域并清理旧的非全局域。
- 清理时先移除缓存条目，下一帧归还 Addressables 引用，避免在 Unity 实际销毁实例之前卸载依赖。

## 动态资源跟随使用者

`ResBase.LoadSprite`、`LoadTexture` 和 `LoadMaterial` 按目标组件保存当前加载句柄。同一控件连续切图时只接受最后一次请求。新资源赋值成功后释放旧句柄，失败保留原图。父对象销毁时释放剩余句柄。单独销毁子组件时，框架每秒回收一次失效绑定。列表项只隐藏或回池时，可以调用 `ReleaseAsset(icon)` 立即解绑并取消尚未完成的赋值。

```csharp
LoadSprite(icon, "Icons/Gold");          // 地址为 Icons/Gold.png
LoadTexture(portrait, "Art/Hero.jpg");  // 图片使用完整地址，无后缀时默认 .asset
```

直接调用 `ResMgr` 加载非 Prefab 时，每次成功加载都要在用完后调用一次 `ReleaseAsset(asset)`。失败返回空值，由加载层清理。非 Prefab 接口保留原来的 `forceGlobal` 参数用于兼容，生命周期由使用者决定。

两个界面共享同一张图片时，各自调用加载接口。直接把 A 的 Sprite 赋给 B 不会产生额外引用。不要对 Prefab 或它的实例调用 `ReleaseAsset`。
