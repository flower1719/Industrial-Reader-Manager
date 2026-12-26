# 工业读码器设备管理平台

**ReaderCollector 1.3.9** · Windows x64 · .NET 10 Native AOT

在一台采集主机上管理多台工业读码器，用浏览器查看设备状态、实时读码和历史记录。平台通过 TCP 主动连接读码器，在本地 SQLite 保存采集结果，也可以将追踪记录批量写入 SQL Server。

支持以 **TCP 服务端** 模式输出条码文本的工业读码器（兼容大华等主流品牌设备）。内置通用协议 `Generic.TcpClient` 直接解析 TCP 字节流，无需安装厂商相机 SDK。接入前请确认设备的输出模式、端口、字符编码和报文分隔符。

[下载 Windows x64 版](https://github.com/flower1719/Industrial-Reader-Manager/releases/download/v1.3.9/ReaderCollector-v1.3.9-win-x64.zip) · [更新说明和校验文件](https://github.com/flower1719/Industrial-Reader-Manager/releases/tag/v1.3.9) · [从源码构建](#从源码构建)

![设备卡片视图，展示六台本机模拟读码器的状态和模拟条码](preview.png)

图中为本机模拟设备。1.3.9 新增卡片视图，可在设备详情中查看首次连接、最近连接和断联时间。连接状态变化时，已打开的详情会自动更新。

## 快速开始

1. 下载 `ReaderCollector-v1.3.9-win-x64.zip`，核对发布页的 SHA-256 后，完整解压到有写入权限的目录。使用预编译包无需安装 .NET SDK。请将程序、两个 DLL 和 `appsettings.json` 保留在同一目录，使用前请阅读并同意包内 [第三方组件许可条款](THIRD-PARTY-NOTICES.txt)。
2. 在解压目录打开 PowerShell，运行以下命令。默认配置仅监听本机回环地址。

   ```powershell
   .\ReaderCollector.Host.exe
   ```

3. 保持终端运行，打开 [读码器采集控制台](http://127.0.0.1:5080/)。首次启动时设置访问密钥并妥善保管。后续可在顶栏修改密钥或退出登录。
4. 进入 **设备管理 → 新增设备**，填写唯一编号、名称、目标主机和端口。多网卡主机可以指定出口网卡，留空时使用系统默认路由。
5. 按设备的输出格式设置报文拆包和业务规则，启用设备并保存。状态变为「在线」后，触发一次实际读码。在 **设备日志 → 实时日志流** 核对条码，再到 **历史检索 → 采码流水** 确认本地入库。

> 首次初始化前，请限制控制台的访问范围。需要远程管理时，先完成密钥设置，再配置监听地址、客户端网段白名单及防火墙规则。建议通过 HTTPS 反向代理访问，避免将管理端口直接暴露到公网。

## 设备与采集规则

| 操作 | 使用说明 |
| --- | --- |
| 管理多台设备 | 在列表与卡片视图间切换，按区域和状态筛选。支持 JSON 导入、导出。批量修改前先导出一份备份，导入时可选择是否覆盖同编号设备。 |
| 排查断线 | 查看设备详情中的首次连接、最近连接和最近断联时间，结合单机或分区域批量连通探测检查网络。断线后程序自动重连，也可手动重连。 |
| 拆分报文 | 支持 ASCII 和 UTF-8，可设置帧头与帧尾。常用帧尾有 `\r\n`、`\n` 和 `\r`，也可填写十六进制字节。没有分隔符时，选择静音切帧，按设备发送间隔调整窗口。 |
| 处理未读码 | 用逗号分隔无码关键字。启用「忽略 NR」后，匹配的消息不进入统计、日志和数据库。如需统计未读码率，请关闭此项。 |
| 过滤重复读码 | 按设备编号和条码在内存中去重，从上次放行时间起算，重复读码不会延长窗口。每台设备可跟随全局配置、关闭去重或自定义时长。 |
| 记录生产环节 | 为设备选择 `TrackIn` 或 `TrackOut`，按需补充主设备、批次与切片类型，供 SQL Server 追踪记录使用。 |

若设备在线却看不到条码，先确认设备已触发并输出数据，再核对帧头、帧尾与编码。实时日志可切换 **HEX** 查看已接收报文的字节。重复读码未出现在流水中时，请同时检查设备的去重窗口和「忽略 NR」设置。

## 数据库与运行维护

首次运行会自动创建 SQLite 数据库。SQL Server 同步默认关闭，连接字符串留空。需要同步时，在 **数据库配置** 填写连接信息和目标表，点击「测试连接」。确认目标表结构和写入权限后，启用批量入库并点击「保存并生效」。支持 `SqlBulkCopy` 和 `MultiRowInsert` 两种批量写入模式。

> 1.3.9 的 Native AOT 构建中，SqlClient 及相关依赖报告了裁剪或 AOT 兼容性警告（`IL2104`、`IL3053`）。本次发布使用模拟设备和临时 SQLite 库验证。启用外部同步前，请在测试库验证所选认证方式、目标表及批量写入。

若希望本地保留未读码记录、外部库只收有效条码，可关闭设备的「忽略 NR」并开启「SQL 不写入 NR」。

启动配置见 [appsettings.json](src/ReaderCollector.Host/appsettings.json)。控制台保存的数据库、去重和留存设置会写入 SQLite，重启后优先使用已保存的设置。界面中的去重时长单位是**分钟**，配置项 `Collector.IngestDedupWindowSeconds` 的单位是**秒**。

默认以程序所在目录为数据根目录，可通过 `Collector.BaseDirectory` 指定独立的持久化目录。

| 默认相对路径 | 内容 |
| --- | --- |
| `data/collector.db` | SQLite 数据库，含设备、系统设置、采码流水和事件。默认明细保留 90 天。 |
| `config/devices.backup.json` | 设备配置快照。 |
| `logs/` | 按设备滚动写入的本地日志，默认保留 30 天。 |
| `fallback/`、`fallback_sqlserver/` | 分别暂存 SQLite 和 SQL Server 写入失败时待补传的 JSONL 记录。 |

写入失败时可在「系统健康」检查磁盘余量与待补传数量。数据库恢复后，后台会定期重试，也可在「数据库配置」点击「立即补传」。确认积压消退后，再用历史检索或目标表核对结果。

### 备份与访问控制

- 升级前先停止采集服务，备份整个数据根目录和本地配置文件，保留尚未补传的数据。
- 1.3.9 已将网页资源内嵌到程序中。旧版安装目录中的 `wwwroot` 会优先加载，升级时请先将它移到备份目录，避免继续使用旧界面。保留原来的数据路径，核对本地配置后再启动。
- SQLite 中可能包含数据库凭据，日志、配置快照和导出文件可能包含网络信息及生产条码。请限制这些文件及其备份的访问权限，勿上传到公开仓库或问题反馈中。
- `Collector.AllowedClientCidrs` 为空时不限制客户端网段，健康检查端点 `/api/health` 无需登录即可访问。通过反向代理部署时，请同时在代理端限制访问来源。

## 从源码构建

使用符合 [global.json](global.json) 的 .NET SDK，项目目标框架为 `net10.0`。在仓库根目录执行以下命令。网页使用原生 HTML、CSS 和 JavaScript，由宿主提供，无需单独构建前端。

```powershell
dotnet restore ReaderCollector.sln
dotnet build ReaderCollector.sln -c Release --no-restore
dotnet test ReaderCollector.sln -c Release --no-build
dotnet run --project src/ReaderCollector.Host -c Release --no-build --no-launch-profile -- --urls http://127.0.0.1:5080
```

在 Windows x64 上发布 Native AOT 程序需安装 Visual Studio 或 Build Tools 的「使用 C++ 的桌面开发」工作负载，包含 MSVC 和 Windows SDK。停止开发实例后执行以下命令。

```powershell
pwsh -NoProfile -File ./Build-Release.ps1
```

[打包脚本](Build-Release.ps1) 需要 PowerShell 7.4 或更高版本。脚本禁用调试符号，检查发布配置，在临时目录解压并用模拟读码器验证登录、采码、去重及重启。通过后可在 `artifacts/` 找到 ZIP 和同名的 `.sha256` 校验文件。

### 代码导航

| 目录 | 职责 |
| --- | --- |
| [ReaderCollector.Host](src/ReaderCollector.Host) | ASP.NET Core 服务、Web 控制台、API、会话验证、客户端网段白名单和 Windows 服务集成。 |
| [ReaderCollector.Protocol](src/ReaderCollector.Protocol) | TCP 连接、拆包、重连和网络诊断。可通过 `ICodeReaderClient` 和静态协议注册扩展设备协议。 |
| [ReaderCollector.Application](src/ReaderCollector.Application) | 设备会话、配置热更新、采集与去重、实时日志推送、批量入库调度和失败补传。 |
| [ReaderCollector.Infrastructure](src/ReaderCollector.Infrastructure) | SQLite 持久化、SQL Server 写入、配置快照、滚动日志和磁盘暂存。 |
| [tests](tests) | xUnit 协议测试与集成测试，使用虚拟读码器覆盖粘包、分片、断线重连、多设备并发、去重和故障恢复等场景。 |

## 开源许可与免责声明

- 本项目源码基于 [MIT License](LICENSE) 开源；二进制分发包中附带的第三方组件（含 `Microsoft.Data.SqlClient.SNI.dll` 与 `SQLitePCLRaw` 等）仍适用 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) 中各自对应的许可条款。
- 本项目为独立开发的第三方通用 TCP 工业读码器采集与管理工具，与浙江大华技术股份有限公司及其关联公司（含浙江华睿科技有限公司）以及其他硬件厂商无任何官方合作、授权或隶属关系。文中提及的厂商或品牌名称仅用于客观说明设备兼容性。
