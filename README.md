# Agate（玛瑙）

Android 优先的 Git 文件浏览器。技术栈：.NET MAUI + LibGit2Sharp，支持亮/暗双主题。

## 构建与运行

前置：.NET SDK 10、`maui-android` / `maui-windows` workload、Android SDK、JDK 17。

源码统一放在 `src/` 下；`Agate.csproj` 已把本机 SDK 路径写进 `AndroidSdkDirectory` / `JavaSdkDirectory`，换机器删掉那两行、改用 `ANDROID_HOME` / `JAVA_HOME` 环境变量即可。

```bash
cd src                                          # 工程目录
dotnet build                                    # 全部目标
dotnet run   -f net10.0-windows10.0.19041.0     # 桌面调试
dotnet build -f net10.0-android                 # 出 APK
# 产物：src/bin/Debug/net10.0-android/com.agate.app-Signed.apk
```

## 当前状态

| 项 | 状态 |
|---|---|
| Windows 构建 / 运行 | 通过，0 警告 0 错误 |
| Android 构建（arm64-v8a） | 通过，0 警告 0 错误 |
| Android 运行期 Git | 真机（Redmi / Android 15）已验证：status / log / diff / commit / **push / fetch / clone（HTTPS）** |

### Android 原生库：已用 NDK 自编

`LibGit2Sharp.NativeBinaries 2.0.324` 没有 android RID。.NET Android 的 RID 兜底会把 `linux-arm64` 的 **glibc** 产物复制成 `lib/arm64-v8a/libgit2-5853918.so`（`e_machine` 也是 AArch64，光看架构分辨不出来），真机 `dlopen` 必失败。所以：

- csproj 里用 `AgateDropForeignGit2` 这个 Target 在 `ResolvePackageAssets` 之后把 NuGet 的 `libgit2-5853918` 从 `NativeCopyLocalItems` / `RuntimeCopyLocalItems` 剔除，否则它会先占位（XA4301）
- 真正的库来自 `src/Platforms/Android/libs/arm64-v8a/libgit2-5853918.so`（NDK r30 交叉编译）

当前产物：libgit2 **1.8.6** + mbedTLS 2.28.9 静态链接，`e_machine=0xB7`，只依赖 `libm.so` / `libdl.so` / `libc.so`，无 `GLIBC_` 符号。

> **版本必须锁在 1.8.x**。LibGit2Sharp 0.32.0 是照 libgit2 **1.8.6** 的 ABI 编的；
> 用 1.9.x 的原生库本地操作看着正常，但任何网络操作（push / fetch / clone）都会在
> `git_proxy_options` 上撞结构体版本校验，报 `invalid version 0 on git_proxy_options`。

复现编译（cmake/ninja 用 Android SDK 自带的那份，NDK 用 r30）：

```bash
NDK=$ANDROID_SDK/ndk/30.0.16248370

# libgit2 1.8 把自己钉在 -std=c90，而 NDK r30 的系统头（linux/swab.h）用了 static inline，
# 直接编会报 "unknown type name 'inline'"。先抬到 C99：
sed -i 's/C_STANDARD 90/C_STANDARD 99/' $SRC/libgit2-1.8.6/src/libgit2/CMakeLists.txt
sed -i 's/C_STANDARD 90/C_STANDARD 99/' $SRC/libgit2-1.8.6/src/util/CMakeLists.txt

# 先编 mbedTLS 静态库（libmbedtls/libmbedx509/libmbedcrypto）
cmake -S mbedtls-2.28.9 -B build-mbedtls -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake \
  -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-24 \
  -DCMAKE_BUILD_TYPE=Release -DENABLE_TESTING=OFF -DENABLE_PROGRAMS=OFF \
  -DUSE_SHARED_MBEDTLS_LIBRARY=OFF -DUSE_STATIC_MBEDTLS_LIBRARY=ON
cmake --build build-mbedtls --parallel 8

cmake -S libgit2-1.8.6 -B out-arm64 -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake \
  -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-24 \
  -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON \
  -DBUILD_TESTS=OFF -DBUILD_CLI=OFF -DBUILD_EXAMPLES=OFF \
  -DUSE_HTTPS=mbedTLS \
  -DMBEDTLS_INCLUDE_DIR=<mbedtls>/include \
  -DMBEDTLS_LIBRARY=build-mbedtls/library/libmbedtls.a \
  -DMBEDX509_LIBRARY=build-mbedtls/library/libmbedx509.a \
  -DMBEDCRYPTO_LIBRARY=build-mbedtls/library/libmbedcrypto.a \
  -DUSE_BUNDLED_ZLIB=ON
cmake --build out-arm64 --parallel 8
llvm-strip --strip-unneeded out-arm64/libgit2.so   # 10.8MB → 2.2MB
```

mbedTLS 3.6 的 tarball 缺 framework 子模块编不了，用 2.28.9。

### HTTPS 与 CA

Android 没有 `/etc/ssl/certs`，mbedTLS 不会自动找到根证书。`TlsBootstrap` 首次启动把 `src/Resources/Raw/cacert.pem`（Mozilla 118 个根证书）复制到私有目录，再通过 `NativeGit` P/Invoke 调 `git_libgit2_opts(GIT_OPT_SET_SSL_CERT_LOCATIONS=12, file, NULL)` 交给 libgit2。拿不到 CA 不阻塞启动，只影响远程拉取。

## 交互

| 动作 | 行为 |
|---|---|
| 短按目录 | 进入下一级 |
| 短按文件 | 操作菜单：用编辑器打开 / 查看属性 |
| 长按任意项 | 进入多选，顶部换成上下文栏（已选 N 项 · 全选 · 复制 · 移动 · 删除 · 重命名 · 压缩） |
| 多选态短按 | 切换该项选中，全取消则自动退出多选 |
| 复制 / 移动 | 写入应用内剪贴板，底部出现「粘贴到此处」，此时 FAB 自动上移让位 |
| 右下 Git FAB | 底部滑出抽屉：全部 M/U/D 文件 + 复选框 + Commit Message + Commit & Push；底部一排「拉取 / 推送 / 操作…」；角标显示变更数 |
| 顶栏分支名 | 点一下进 Git 操作页：拉取（rebase/merge）、推送、rebase 冲突的继续/中止、分支切换与新建、最近提交、丢弃改动、撤销上次提交 |
| 更多 → 提交历史… | 完整提交历史，每批 60 条滚到底自动续；点某条进详情看该次提交改了哪些文件，再点文件看这次提交的 diff |
| 更多 → 克隆仓库… | 输入 HTTPS 地址 → 选父目录 → 克隆，进度显示在顶栏路径上，完成后自动切到新仓库 |
| 右下 + FAB | 新建文件，支持 `docs/a.md` 直接建子目录 |

实现要点：

- **长按**：MAUI 没有内置 LongPress，用 `PointerGestureRecognizer` 按下起 420ms 计时。松手会补发一次 Tap，用 `_suppressNextTap` 吞掉，否则会误触发菜单。
- **勾选即 stage**：抽屉里勾上就 `StageFile`、取消就 `UnstageFile`；Commit 走 `CommitPaths`，内部先 `Unstage("*")` 再按勾选重新 stage，保证未勾选的不会被顺带提交。
- **压缩**：`System.IO.Compression`，目录按相对路径展开进 zip，不引第三方库。
- **同名冲突**：复制/移动/压缩遇到同名一律追加 ` (n)`，不覆盖。
- **Debug 必须关解释器**：Android 的 Debug 默认开解释器 + 分层编译。libgit2 的 `git_diff_foreach`
  回调是 native→managed 委托，在解释器下会触发 Mono 断言 `Patch.PrintCallBack: Store local
  stack type mismatch`，进程直接 SIGABRT（没有 managed 异常，logcat 里只有 abort message，
  看起来像"点一下闪退"）。csproj 里 `UseInterpreter=false` +
  `System.Runtime.TieredCompilation=false` 之后 diff / status 才稳定。

## API

`GitService`：

- `GetFilesWithStatus(repoPath)` → `IReadOnlyList<FileItem>`
- `GetChildrenAsync(repoRoot, relativePath)` → 分层读取，供文件浏览器下钻
- `GetWorkingChanges(repoRoot)` → 整个工作区的 M/U/D，供 Git 抽屉
- `StageFile / UnstageFile` → 支持 `(repoRoot, relativePath)` 与绝对路径两种重载
- `CommitPaths(repoRoot, message, paths, token?)` → 只提交勾选的文件
- `DeleteFile(path)` / `FileOperations.*` → 删除、复制、移动、重命名、压缩
- `CloneAsync(url, localPath, IProgress<double>?)` → HTTPS 克隆，进度回调是百分比（不把原生库类型漏给界面层）
- `FetchAsync / PullAsync(strategy) / PushAsync(force)` → 手动同步，返回 `GitOpResult`
- `IsRebaseInProgress / ContinueRebaseAsync / AbortRebaseAsync` → rebase 冲突现场不收尾，交给用户决定继续还是中止
- `ListBranches / CreateBranch / SwitchBranch / DeleteBranch` → 切远端分支时自动建同名本地分支并设上游
- `GetHistory(take, skip)` → 最近提交列表（拓扑 + 时间排序，skip 供分页续取）
- `GetCommitDetail(sha)` → 提交元信息 + 文件变更清单（`CommitDetail` / `CommitFileChange`，字母 A/M/D/R/C/T）
- `GetCommitFileDiff(sha, path)` → 单次提交对单个文件的 patch（二进制返回 null）
- `DiscardChangesAsync / UndoLastCommitAsync` → reset --hard / reset --soft HEAD^
- `CommitAndPush(repoPath, message, token?)` / `CommitAndPushAsync(...)`
- `ProbeNativeLibrary()` → 原生库自检，返回 `libgit2 <ver> (sha ...)` 或异常原因

`FileItem`：`Name` / `FullPath` / `RelativePath` / `IsDirectory` / `GitStatus`，计算属性 `StatusLetter`（M/U/D）、`HasChanges`。

## 双主题

色值直接写在各属性的 `AppThemeBinding` 里。

**不要用 `OnAppTheme` 资源再 `StaticResource` 引用**：`Border.Stroke`、`Path.Stroke` 是 `Brush` 类型，`OnAppTheme<Color>` 混用会在 XAML 解析期直接崩溃，且 WinUI 不打任何日志（进程静默退出，只能靠对照实验定位）。

## 演示仓库

首次启动在 `FileSystem.AppDataDirectory` 下创建：

- `test-repo/` — 含 `/src` `/docs` `/notes`，预置 M / U / D 三种未提交状态
- `test-repo-origin.git` — 本地 bare 仓库，作为 `origin`，因此 Commit & Push 离线也能完整走通

## 目录

```
Agate/
├─ src/                               MAUI 工程根（Agate.csproj 所在）
│  ├─ App.xaml(.cs) / MauiProgram.cs  应用入口与初始化
│  ├─ Pages/                         各界面
│  │   ├─ MainPage.xaml(.cs)          文件列表 + 多选栏 + FAB + Git 抽屉
│  │   ├─ GitOpsPage.xaml(.cs)        Git 操作中心：拉取/推送/rebase/分支/历史/重置
│  │   ├─ CommitHistoryPage.xaml(.cs)  完整提交历史（分页续取）
│  │   ├─ CommitDetailPage.xaml(.cs)   单次提交：message + 文件清单 + 该次 diff
│  │   ├─ EditorPage.xaml(.cs)        编辑器（缩放 / Markdown 预览 / 源码）
│  │   ├─ ArchivePreviewPage.xaml(.cs) 压缩包多层预览
│  │   ├─ ImagePreviewPage / SvgPreviewPage(.xaml.cs)  图片 / SVG 查看
│  │   ├─ MediaPage(.xaml.cs)         音频 / 视频播放
│  │   ├─ FontPreviewPage(.xaml.cs)   字体预览
│  │   ├─ DiffPage(.xaml.cs)          变更 Diff
│  │   └─ SettingsPage(.xaml.cs)      设置
│  ├─ Services/                      业务服务
│  │   ├─ GitService.cs               Clone / 状态 / Stage / Commit+Push / 分支 / rebase / 原生库自检
│  │   ├─ NativeGit.cs                git_libgit2_opts 的 P/Invoke
│  │   ├─ FileOperations.cs           复制 / 移动 / 删除 / 重命名 / 压缩
│  │   ├─ ArchiveService.cs           压缩包不解压列举（SharpCompress）
│  │   ├─ LocalServerService.cs       本机文件共享服务器
│  │   ├─ MarkdownPreview.cs / CodePreview.cs / SvgPreview.cs  各类预览渲染
│  │   ├─ FileKinds.cs / BookmarkStore.cs / AppSettings.cs / AppLog.cs / StatusBar.cs
│  │   ├─ StorageAccess.cs            Android 存储权限适配
│  │   ├─ TlsBootstrap.cs             Android CA bundle 注入
│  │   └─ TestRepoFactory.cs          演示仓库生成
│  ├─ Models/FileItem.cs              文件项 + GitFileStatus + 选中态
│  ├─ Converters/GitStatusColorConverter.cs
│  ├─ Resources/                      AppIcon / Splash / Images(TDesign) / Fonts / Raw(cacert.pem)
│  └─ Platforms/Android|Windows/
└─ README.md / .gitignore / .gitattributes
```

路径约定：仓库内相对路径一律 `/`，落盘时才转平台分隔符，`RepoPath.Combine` 拒绝 `../` 越界。
