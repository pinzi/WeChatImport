# WeChatImport · 微信导入助手

**Windows x64 · .NET 10 · 简体中文**

把分散在多个文件夹里的旧版微信电脑版记录，按账号整理成微信可以尝试识别的工作副本。适合换机、重装后仍保留多份旧版数据，需要逐份找回聊天记录的用户。

[下载发布版](https://github.com/pinzi/WeChatImport/releases/latest) · [快速开始](#快速开始) · [兼容性](#兼容性) · [清理与恢复](#清理与恢复) · [从源码构建](#从源码构建) · [更新日志](CHANGELOG.md)

> [!IMPORTANT]
> **准备完成 ≠ 导入成功。** 本项目是非官方的本地辅助工具，不调用微信导入接口，不直接合并或解密数据库。微信是否识别副本、如何处理已有消息，取决于客户端。助手无法保证追加、去重或回滚，也不会自动备份现用记录。重要资料请先独立备份并验证可恢复性。

## 快速开始

### 1. 下载并运行

从 Releases 选择一个压缩包，解压后运行 `WeChatImport.exe`。不要在微信数据目录或待扫描的历史目录内解压。

| 下载项 | 适用场景 |
| --- | --- |
| `WeChatImport-v2.4.0-win-x64.zip` | **推荐**。自带 .NET 运行时，无需单独安装。 |
| `WeChatImport-v2.4.0-win-x64-framework.zip` | 精简版，需已安装 .NET 10 Windows Desktop Runtime x64。 |
| `SHA256SUMS.txt` | 两个压缩包的 SHA-256 校验值。 |

在下载目录执行以下 PowerShell 命令，对照同一版本的校验文件检查压缩包是否完整：

```powershell
Get-FileHash .\WeChatImport-*.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

### 2. 选择账号和历史目录

1. 启动时自动定位 `xwechat_files`。若未找到，点 **手动指定**，选择现用的 `xwechat_files` 或其上级目录。
2. 在 **导入账号** 中核对本地账号标识、分库数和目录名。只有一个可确认账号时自动选择；有多个时请手动选择。这里显示的不是昵称，也不代表当前登录状态。
3. 点 **选择目录**，选择装有历史记录的上级文件夹。助手会递归扫描；切换账号后自动重扫。点击列表行可查看完整路径和不能处理的原因。

例如，选择下图中的 `历史记录` 目录，就能同时扫描两份旧库。示例中的账号和目录均为虚构。

```text
历史记录/
├── 旧电脑/
│   └── demo_user/
│       ├── Msg/
│       │   ├── MicroMsg.db
│       │   └── Multi/
│       │       ├── MSG0.db
│       │       └── MSG1.db
│       └── FileStorage/
└── 换机前/
    └── demo_user/
        └── Msg/
            ├── MicroMsg.db
            └── Multi/
                └── MSG0.db
```

### 3. 逐份核对

1. 第一次建议只勾选一份。通过系统托盘**完全退出微信**，点 **准备下一份**，再次核对账号和路径。
2. 等助手提示副本已就位，再登录对应微信账号。找一条日期明确的旧消息，同时检查近期聊天和附件。文件夹出现或文件时间改变都不能证明导入成功。
3. 完全退出微信，回到助手。确认成功点 **已导入**；没有识别或无法确认，点 **未识别，跳过**。这是你的手动标记，不是微信返回的结果。
4. 若仍有勾选项，助手会按列表顺序准备下一份。只想记录当前结果时，请先取消其他勾选。

> [!WARNING]
> 如果微信提示覆盖、近期消息缺失或仍在加载，停止操作并保留全部目录。不要用旧库替换现用库。跳过不会撤销微信可能已经写入的消息。

## 兼容性

| 数据或环境 | 处理方式 |
| --- | --- |
| 同账号旧版 `Msg` | 检查 `MicroMsg.db` 和从 `MSG0.db` 起连续、非空的编号分库。合格的未处理项默认勾选。 |
| 同账号 `Msg_bak` | 可手动选择，仅在副本中整理为 `Msg`，可能与主库重复。 |
| 新版 `db_storage` | 用于识别本机账号，不支持把另一份新版数据库直接追加到现用库。 |
| 手机备份、散落数据库、分库缺失、其他账号 | 显示原因，不允许强制导入或跨账号操作。 |
| 网络路径、D 盘、目录链接或挂载点 | 当前版本不支持。请使用允许的本地路径。 |

识别依据是目录布局和文件特征，不能反推出精确客户端版本。账号识别需要 `all_users\login` 下的标识与非空消息库目录唯一匹配。旧库账号名不一致时，请核实原件，不要通过改名强行匹配。

## 文件如何处理

助手在 `xwechat_files` **旁边**创建工作目录，而非向现用消息库写入。每次只准备一份，先清点文件，再复制并核对 SHA-256。目标盘需要至少容纳本次副本，并额外保留 **10 GiB** 空间。此前保留的批次也会占用磁盘。

| 目录 | 用途 |
| --- | --- |
| `xwechat_files` | 微信正在使用的数据，助手不覆盖、不清理。 |
| `WeChat Files` | 待微信识别或待用户确认的副本。若已有无法确认归属的同名目录，助手会停止。 |
| `WeChatImport-<批次>.partial` | 尚未提交的副本，不能视为导入成功。 |
| `WeChatImport-<批次>.imported` / `.skipped` | 按用户标记改名保留的工作副本。 |
| `WeChatImportResults` | 清理后保留的小型批次标记，含历史路径和校验信息，不含聊天正文。 |

## 清理与恢复

- **重试**：手动勾选标有“可勾选重试”的目录，点击 **重新导入**。重试会创建新批次，不复用上次副本，可能带来重复消息。
- **中断**：重新选择相同账号和历史目录。若有待确认批次，先核对该批次，不要手动移动或删除工作目录。
- **副本变化**：跳过时若检测到数据库与日志成对变化，助手会只读复核原始库。仅在通过受限校验并再次确认后才会保留变化并跳过；其他异常仍会阻止切换。
- **清理**：退出微信后点 **清理临时目录和备份**。列表默认不勾选，显示目录、大小和类型；旧版备份需单独选择。点 **核对清单** 后确认每一项。助手请求 Windows 移入回收站，过大的目录可能被永久删除。清理不是撤销导入。

## 从源码构建

在安装了 .NET 10 SDK 和 Windows 桌面开发组件的 Windows x64 环境中，从仓库根目录执行：

```powershell
dotnet build .\src\WeChatMerge.csproj -c Release
dotnet publish .\src\WeChatMerge.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -o .\artifacts\standalone
```

产物为 `artifacts\standalone\WeChatImport.exe`。构建精简版时改用 `--self-contained false`，移除 `IncludeNativeLibrariesForSelfExtract`，并选择不同的输出目录。

| 源码 | 职责 |
| --- | --- |
| [Program.cs](src/Program.cs) | Windows Forms 主界面、账号切换及批次操作 |
| [Discovery.cs](src/Discovery.cs) | 现用目录定位、账号匹配、历史库扫描 |
| [NativeImport.cs](src/NativeImport.cs) | 副本准备、结果标记与重试 |
| [Storage.cs](src/Storage.cs) | 文件清点、空间检查、复制与校验 |
| [Cleanup.cs](src/Cleanup.cs) / [CleanupDialog.cs](src/CleanupDialog.cs) | 清理范围校验和二次确认 |

## 隐私与反馈

助手在本机处理文件。工作副本仍属于敏感资料，请像保护原始记录一样保护它们。反馈问题时请附助手版本、Windows 和微信版本、操作步骤、脱敏后的错误提示及示例目录结构。**请勿上传聊天数据库、附件、真实账号、完整本机路径或批次标记文件。**

本项目与微信及腾讯无隶属关系。请仅处理本人拥有或已获授权的数据。
