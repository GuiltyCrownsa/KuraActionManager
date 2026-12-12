# Kura 动作管理器

VRChat Avatar 用的动作管理器：动作分组与多级菜单、批量导入、缩略图拍摄、循环动作、镜像与变速、同步舞蹈、物件开关，一键安装进 Avatar。

## 界面（旧版示意）

**动作编排**：左侧管理大菜单分组与容量，右侧拖入动作、配乐、缩略图、后续动画。

![动作编排](Docs/screenshots/01-arrange.png)

**缩略图**：批量拍摄、单张重拍、补齐缺失；透明背景，按可见像素自动居中。

![缩略图](Docs/screenshots/02-thumbnails.png)

**设置**：高度调整、头部固定、动作镜像/变速、同步舞蹈、物件开关等统一在这里配置，底部显示参数占用 bit 数。

![设置](Docs/screenshots/03-settings.png)

## 通过 VCC / ALCOM 安装

1. 打开 VCC（或 ALCOM）→ **Settings → Packages**
2. 在 **Repositories** 一栏点 **Add Repository**
3. 粘贴：

```
https://guiltycrownsa.github.io/KuraActionManager/index.json
```

4. 回到项目页，在 **Manage Project** 里勾选 **Kura 动作管理器** 并安装。
5. 之后有新版本时，VCC/ALCOM 会在这个列表里提示更新，点一下即可升级。

## 依赖

- VRChat Avatars SDK 3.7.0 以上（实测 3.10.6）
- [Modular Avatar](https://vpm.nadena.dev/) 1.10.0 以上

如果 VCC 提示找不到 `nadena.dev.modular-avatar`，请先把 MA 的仓库加进来：

```
https://vpm.nadena.dev/vpm.json
```

## 导入与导出动作预设

在「王冠Kura → 动作管理器」中选择配置，点击「导出动作预设」，将 .unitypackage 保存在工程 Assets 目录之外。包中包含通用配置及引用的源动作、后续动画、表情、音乐、物件与依赖。插件生成的控制器和拍摄模型不会随预设导出。分享前请核对素材的使用许可。

在目标工程中安装插件和所需依赖，完整导入 .unitypackage。在「安装到角色」中指定目标，展开「导入的动作预设」，选择包名，点击「应用动作预设」并保存场景。也可以直接拖入通用动作配置。管理器会为目标角色创建独立配置。目标角色缺少的表情形态键将跳过，请核对应用报告。

选择「不使用」会返回原来的角色配置。仅在下拉栏中选择或切换不会更改场景。列表未更新时可点击「刷新」。

## 拍摄素体

可以选择「跟随安装角色」或「自定义素体」。自定义时，拖入带有效 Humanoid Animator 的预制体或场景角色。拍摄选择按本机工程保存，只影响之后生成的缩略图。

如果工程已有匹配的辉夜原装模型及 lilToon，插件可自动识别并用作拍摄素体。有本地轻量拍摄数据时优先使用轻量版本。公开包不含模型、材质或贴图。未安装辉夜也能直接使用动作管理器。

## 更新动作与控制体积

「设置 → 生成时精简动作」默认开启。插件在副本上精简 Humanoid 肌肉曲线，不改源动画。单份动作只有在 Unity 估算体积减小时才使用精简副本。应用报告中的数据为动画数据估算，实际压缩结果随项目而异。关闭选项并重新应用可以保留源肌肉关键帧。

升级或切换精简选项后，首次应用可能需要重新生成。后续点击「应用改动（自动增量）」会复用未修改的片段。已有生成资源经手动编辑时，可用「强制完整重建」。保存场景后，按需点击「清理旧动作包」检查闲置资源。

更新已安装的动作包会替换该安装，无法通过 Unity 撤销恢复。若需要保留旧版，请先单独保存角色预制体和配置。

## 仓库结构

```
Packages/com.kura.actionmanager/   包本体（Editor 脚本）
.github/workflows/release.yml      打版本：压 zip + 生成 unitypackage + 发布 Release
.github/workflows/build-listing.yml 生成 VPM 列表 index.json 并发布到 GitHub Pages
source.json                        列表源配置
```

## 开发与发布

包在 Unity 工程里开发（`Packages/com.kura.actionmanager`），改完同步到本仓库：

```powershell
pwsh -File Tools\sync.ps1 -UnityProject "你的Unity工程路径" -Commit "feat: 说明"
```

发布新版本：

1. 改 `Packages/com.kura.actionmanager/package.json` 里的 `version`
2. 同步并推送
3. GitHub → Actions → **Build Release** → Run workflow
4. Action 会压 zip、生成 unitypackage、发 Release，并自动触发 **Build Repo Listing** 更新 `index.json`
5. VCC/ALCOM 里刷新一下就能看到新版本

旧版本的 Release 不要删除，否则使用源码管理的项目会失效。
