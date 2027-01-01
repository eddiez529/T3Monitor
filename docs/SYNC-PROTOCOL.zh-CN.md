# T3 Monitor 多机同步 v2

[English](SYNC-PROTOCOL.md) · [快速上手](../README.zh-CN.md)

## 部署私有同步中心

适用于同一用户的可信设备。共享令牌可以读取全部摘要、写入所有非保留环境，并修改包括中心在内的所有在线环境的处置。请选择可信私网或 HTTPS 反向代理。明文 HTTP 会向网络观察者暴露令牌与摘要。本版不提供设备级权限隔离或 OAuth。

1. Windows 安装 .NET 10 SDK 后运行 **Launch-T3MonitorHub.ps1 -PublishOnly**，默认目录为 **%LOCALAPPDATA%\T3-Monitor\hub**。两个启动脚本均支持 **-OutputDirectory**、**-PublishOnly** 和 **-Rebuild**。请指定仓外专用目录。更新前退出相应程序，完整备份程序、配置、令牌和缓存，保留旧目录用于回退。
2. 在程序旁单独建立 **sync.token**。用密码管理器生成 32 字节随机值，编码为 64 个十六进制字符。限制目录权限，通过独立安全渠道传递，切勿放进命令行。将 **hub.config.json** 保存为 UTF-8。以下示例仅供本机或反向代理连接。

~~~json
{
  "listen": ["127.0.0.1:8765"],
  "allowWildcardListen": false,
  "staleAfterSeconds": 30
}
~~~

3. 使用相同目录运行 **Launch-T3MonitorHub.ps1**。验证带鉴权的健康接口和汇聚结果。仅启动进程不能证明可用。需要直连时改为明确的局域网或 VPN 地址。更换令牌后重启中心并重连客户端。
4. 在「设置 → 多机同步」中提供地址与令牌，启用同步。可选择读取与上报，也可只查看远端。中心已采集本机时关闭客户端上报。令牌单独存放在客户端旁的 **sync.token**。

省略 **localEnvironmentId** 时仅汇聚。要采集本机，填入 T3 的 **environment-id** 文件值。**localDisplayName** 省略时使用安全截断至 24 个 UTF-16 单元的机器名。**localClientConfigPath** 默认为相对中心的 **../app/t3-monitor.config.json**。数据目录优先使用 **localUserDataDir**，其次为客户端的 **CustomT3UserDataDir**，最后为运行用户的默认目录。采集器每次只读已保存配置，读取失败沿用上次有效值。

Core 和 Hub 使用 .NET 10。在 Linux 可按标准方式执行 **dotnet publish src/T3Monitor.Hub -c Release -r linux-x64 --self-contained false -o /path/to/new/folder**，安装对应 ASP.NET Core 运行时，配置上述两个文件，在发布目录运行 **dotnet T3Monitor.Hub.dll**。本版未做 Linux 实机验证。

## 接口

监听允许明确的 IPv4:端口、[IPv6]:端口，端口 1–65535。通配监听须启用 **allowWildcardListen=true**。客户端允许 HTTPS 根地址。HTTP 默认仅允许 localhost、回环、RFC 1918、CGNAT 和 IPv6 ULA 字面地址。映射 IPv4 按 IPv4 判断。其他 HTTP 地址须显式设置 **AllowInsecureHttp=true**。禁止用户信息、查询、片段、重定向和代理转发。中心自身提供 HTTP。

~~~text
GET /api/v2/health
GET /api/v2/environments/snapshots
PUT /api/v2/environments/{environmentId}/snapshot
PUT /api/v2/environments/{environmentId}/dispositions
~~~

所有请求须携带唯一的 **Authorization: Bearer** 请求头。未授权返回空体 401，已授权的 v1 请求返回 426。JSON 使用 camelCase、枚举名称和 UTC 时间。详见[协议记录](../src/T3Monitor.Core/SyncContracts.cs)。拒绝未知及重复字段。健康接口返回服务端时间、版本、离线阈值及 **ok** 或 **degraded**。列表包含接收时间、版本、快照与可见处置。

首次快照 PUT 使用 **If-None-Match** 和单个星号，更新使用 **If-Match** 及带双引号的十进制快照版本。持久化成功才返回 200。409 后重新拉取并重新采集，禁止重放过期操作。非法请求返回 400，写入保留环境返回 403，超限返回 413，持久化失败或容量耗尽返回 503。每次 PUT 最多 524288 字节，最多 32 个环境，每环境含隐藏项最多 4096 条处置，页面总限为单次 PUT 限额的 33 倍。

处置包含 **protocolVersion=2**、**threadId**、**messageFingerprint** 和 **action**（done、pin、unpin）。独立版本从带双引号的零开始。已办取消置顶，重新置顶再取消仍保留已办。真实阻塞和唤醒不受影响。消息指纹改变时旧处置失效。隐藏线程仅在私有缓存保留处置，GET 不返回。离线、隐藏、消息或版本变化均拒绝旧请求并返回 409。回执不确定时应重新核对。

## 隐私与兼容

仅在来源端判断当前正常完成回合的末条非流式助手消息。最后非空行必须独占标签，且位于顶层反引号或波浪号代码围栏外。允许一对紧贴的双星号。引用、列表、同行多标和普通问句不触发。英文标签和中文两种括号写法映射为 PendingChoice、PendingConfirm、PendingAction。自定义标签仅含配对括号及内部字母、数字、连字符或下划线。审查者仍排除智能提醒。

仅投影可见标识或稳定别名、清洗后的标题、角色、模型简称、状态、相对时长、子代理摘要、计数和处置。环境、线程及消息标识经长度前缀编码，SHA-256 前 16 字节转为十六进制指纹。正文、原始消息标识、路径、工具详情和凭据均排除。请勿在标题与别名中写入秘密。敏感标题变为 **[redacted]**，兼容旧占位 **已隐藏**。

通用来源使用 **Direct** 兼容旧协议，旧客户端及开启 Charter 的接收端可能显示该值。仅审查推进仍表示全部运行线程均为已确认审查者。通用客户端隐藏协作芯片，尊重来源可见性。界面语言不改变枚举值。

客户端每 5 秒拉取，每 10 秒及 WAL 变化时重新采集。中心采集周期同为 10 秒及 WAL 变化。用服务端接收年龄加单调时钟推进，严格超过阈值才判离线，默认 30 秒。缺少样本显示未知，有效空样本显示零。离线冻结时长并从实时计数移除历史提醒。处置不刷新在线时间。主缓存损坏后验证备份并隔离损坏文件。导入 v1 缓存不伪造指纹。回退须整体恢复匹配版本的备份，不能自动回写之后的新处置。
