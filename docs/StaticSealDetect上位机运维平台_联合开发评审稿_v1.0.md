# StaticSealDetect 上位机运维平台联合开发评审稿

**版本 v1.0 · 待评审 · 适用团队为管理平台、上位机、现场工艺与运维**

已确认的业务前提是所有工序共用一套 StaticSealDetect 程序，各现场分别配置 PLC、点位及上传规则。本文细化原《维护平台对接方案》第 3、6、7 节。除“源码现状”外，下述接口、表、页面和默认数值均为拟议设计，尚未部署。示例编号与数量只用于联调。

## 1. 评审结论

**一个版本只上传一次。平台按终端清单决定发给谁，现场按生产状态决定何时可以切换，独立更新器负责切换和恢复。** 允许不同线体、不同工序长期运行不同版本。程序更新不修改现场参数。下载可在生产中限速进行，安装会有短暂停采，必须安排维护条件。

| 需要决策 | 建议首期规则 | 目的 |
|---|---|---|
| 更新对象 | 一次独立部署一个 deviceId，固定 appId 为 static-seal-detect | 一台工控机连接多台 PLC 只升级一次 |
| 发布范围 | 单台、多选、按线体与工序组合、全部兼容终端，均可排除、锁定 | 同一软件支持定向发布和全量发布 |
| 全量发布 | 发布时冻结名单，先试点，人工确认后按批次放行 | 既能一次建任务，也能限制生产影响 |
| 安装时机 | 默认现场确认加维护窗口。可靠空闲信号通过验收后按工序开放自动安装 | 避免运行中退出采集 |
| 更新方式 | 签名完整包、独立版本目录、稳定启动器、失败回切 | 第一阶段不做差分包或 DLL 热替换 |
| 首次接入 | 旧机逐台或通过已有受管部署工具安装基础版，先备份再迁移 | 未接入客户端无法接收平台任务 |
| 暂缓 | 自动长期版本策略、云端配置恢复、点位下发、远程 PLC 写入 | 不扩大首期发布权限 |

### 首期业务示例

发布 1.5.0 修复静密封上传问题。先选 W3 的 IPC-001 试运行。成功后再次使用同一个版本，选择所有线体的静密封工序。后续公共程序升级时选择全部兼容上位机。第一次任务成功的设备在第二次预览中显示“已达目标”，不会重复安装。

## 2. 源码现状和双方分工

| 当前实现位置（仓库内相对路径） | 现场风险或可复用能力 | 首期改造与责任方 |
|---|---|---|
| StaticSealDetect / ServerControlSystem/ServerControlSystem.csproj | .NET 8 WPF，x64 | 客户端在构建时写入版本和构建号，输出 win-x64 包及依赖清单 |
| ServerControlSystem/ViewModels/MainWindowViewModel.cs · AddVersionShow | 从当前工作目录启动 update/update.exe | 复用“检查更新”入口，改为查询本机任务和展示进度，旧入口不能绕开授权 |
| ServerControlSystem/App.xaml.cs · OnInitialized、OnExit | 已支持 PLC、OpenProtocol、Hybrid。退出时并行停止，最多等 3 秒后退出 | 客户端增加维护协调器，在退出前先完成有序停采和落盘。不能用原 OnExit 表示安全停机成功 |
| Communication_Infrastructure/Service/AutoRestartService.cs | 每日 09:00 直接启动新进程再退出旧进程 | 定时重启、手动重启和升级共用互斥锁与安全退出流程，统一经 Launcher 启动。升级期间跳过定时重启 |
| ServerControlSystem/Services/PlcMonitoring/PlcUploadQueue.cs | 内存 Channel 容量 2000，出队即减计数，之后才上传。多目标上传可能部分成功 | 按事件和目标分别持久化，检查在途请求与确认结果。禁止仅判断 QueueLength |
| ServerControlSystem/Helpers/XmlConfigHelper.cs、Server/ConfigManager.cs、App.xaml.cs | Config 依赖当前目录，数据库连接使用 BaseDir 占位符，切换版本后可能读错库 | 统一数据根目录。迁移前记录解析后的实际路径，区分远程库和本地文件 |
| 管理后端 / Model/SystemApplications/SystemApplicationDtos.cs | 有应用授权、LineCodes、DeviceCodes | 复用角色与线体授权。新增独立终端资源范围，禁止把 PLC 或 IoT 编号当成运维终端编号 |
| 管理平台 / Vue 3、.NET 8、SqlSugar、SQL Server | 现有菜单、认证、HostedService、消息推送可复用 | 新增运维业务模块、调度器、包存储、设备专用认证。无需更换平台架构 |

**边界** 平台不直接连接工控机桌面。上位机主动以 HTTPS 访问维护平台。平台不可用时继续原有生产采集，只暂停新安装。平台心跳不替代 PLC 本地采集、业务上传和现场联锁。

## 3. 身份与发布范围

### 3.1 终端归属

- 工厂 → 车间 → 线体 → 工序 → 工位 → 终端实例。按稳定编码关联，显示名可改。工序字典跨线共用，例如 STATIC_SEAL。工位归属使用线体下的工位 ID。
- 每个安装实例保留一个随机 installId，平台注册后分配永久 deviceId。IP、主机名、MAC 用于展示排错。克隆系统镜像不得复制终端凭据、待发送记录和注册状态。
- 现场使用平台生成的单次短期注册码，默认 30 分钟，绑定允许的线体和工位。服务端确定最终归属，终端自报标签不能扩大权限。注册使用独立设备凭据，支持吊销和轮换。已登记身份在切换版本后保持不变。
- 更换电脑时由管理员解绑旧凭据，原终端留历史，新终端重新登记并关联替换关系。终端调线或改归属时增加 assignmentRevision，暂停其未安装任务，管理员重新预览确认。
- 同一实例服务多个工序时维护多条工位关联。任一工序命中会影响整台实例。预览列出所有受影响工位，权限不足则阻止选择。安装前所有关联工位必须同时允许停机。

### 3.2 选择规则与验证数据

同一筛选维度内取并集，维度间取交集。先限制操作者可见范围，再按 appId、系统架构、运行时、更新器最低版本和允许来源版本匹配。再应用工序、线体、指定终端和排除条件。显式选择不得绕过锁定、兼容性或权限。最终以 deviceId 去重。

| 终端 | 线体 | 工序 | 当前版本 | 状态 | 目标 1.5.0 的默认处理 |
|---|---|---|---|---|---|
| IPC-001 | W3 | 静密封 | 1.4.0 | 在线 | 可更新 |
| IPC-002 | W3 | 氦检 | 1.4.0 | 生产中 | 可入选，等待维护 |
| IPC-003 | W1 | 静密封 | 1.3.0 | 离线 | 可入选，上线后重新核验 |
| IPC-004 | W1 | 静密封 | 1.5.0 | 在线 | 已达目标 |
| IPC-005 | W2 | 扭矩 | 1.4.0 | 版本锁定 | 跳过 |
| IPC-006 | W3 | 静密封 | 1.6.0 | 在线 | 高版本，禁止隐式降级 |

在拥有全厂权限、来源版本兼容且未指定额外排除的条件下，验收预期如下。

| 操作 | 最终目标 |
|---|---|
| 只选 IPC-001 | IPC-001 |
| 手动勾选 IPC-001、IPC-002 | IPC-001、IPC-002 |
| W3 与静密封同时满足 | IPC-001 |
| 全部静密封工序 | IPC-001、IPC-003 |
| 全厂兼容终端 | IPC-001、IPC-002、IPC-003 |
| 全厂排除 IPC-002 | IPC-001、IPC-003 |

**发布确认** 预览返回候选数、可更新、待上线、生产中、跳过原因、受影响工位及名单摘要。状态统计允许交叉，最终总数按唯一终端计。审批绑定包摘要、名单摘要和策略。提交时服务端重新计算，摘要变化返回 409，重新审批。发布后新增终端不补入旧任务。现场状态变化只改变是否可执行，不能暗中增加目标。

**冲突处理** 同一终端同一时刻最多一个有效安装任务。遇到已有活动任务时提示冲突，需显式取消未安装目标或等其完成。手动任务优先于后续自动策略。长期策略优先级为锁定、终端、线体与工序、工序、线体、全厂。同级冲突禁止生效。常规版本按 SemVer 比较，禁止字符串比较。相同版本号与架构的包一经发布不可替换。

## 4. 页面与操作

### 4.1 平台菜单

| 页面 | 核心内容 | 关键操作 |
|---|---|---|
| 上位机运维 / 运维总览 | 心跳、版本分布、待维护、失败、回滚、运行模式 | 按工序或版本下钻 |
| 终端管理 | 组织树、工位、终端编号、当前版本、锁定、最后在线、队列及在途数 | 注册、改归属、换机、锁定、批量更新 |
| 版本仓库 | 版本、构建号、架构、依赖、允许来源版本、签名、包大小、说明 | 上传、校验、发布、禁用。记录保留供审计 |
| 更新任务 | 目标数、当前批次、状态分布、窗口、失败原因 | 预览、审批、放行、暂停、撤回、重试、回滚 |
| 操作审计 | 操作人、审批人、终端、包、任务、执行时间线 | 查询、导出脱敏结果 |

菜单通过项目现有初始化机制增量添加，保留生产旧账号原权限。新增发布和回滚权限默认不给普通账号。开发人员上传，运维人员建任务，线体负责人仅能操作授权范围，全厂发布与批量回滚需不同人员复核。权限在服务端对列表、预览、审批、下载、执行逐项检查。

### 4.2 平台发布向导线框

```text
创建更新任务       ① 版本       ② 终端       ③ 策略       ④ 复核

软件  StaticSealDetect       目标  1.5.0 / win-x64       签名 已验证
范围  ○ 指定终端    ● 按条件选择    ○ 全部兼容终端
线体  [W3 ×]       工序 [静密封 ×]      当前版本 [低于目标]
      [选择终端]    [排除终端]           [预览受影响工位]

命中 2 台       可更新 1 台        跳过 1 台（版本更高）
终端          工位         当前版本     计划动作       原因
IPC-001       W3-SS-01    1.4.0       试点安装       等待现场确认
IPC-006       W3-SS-02    1.6.0       跳过           禁止普通降级

安装 [现场确认]   窗口 [12:00–13:00]   时区 [Asia/Shanghai]
试点 [选择设备]   每批 [10] 台          同线同时停机 [1] 台
[保存草稿]        [导出名单]            [提交审批]
```

终端选择弹窗每页 30 条，支持搜索、多选、跨页保留、全选本页、全选全部筛选结果、取消全选和排除。全选全部由后端按筛选条件解析。详情页展示每台当前阶段、目标与实际版本、等待原因、最近回执、耗时和回滚结果。离线与生产中不能显示为安装失败。

### 4.3 WPF 维护平台页面

```text
维护平台     [启用]    服务地址 [HTTPS 地址]    [测试连接]
注册码       [仅首次登记]                     [注册终端]
终端编号     IPC-001          W3 / 静密封 / 01（平台确认）
连接状态     在线             最近心跳  10:30:00
当前版本     1.4.0           目标版本  1.5.0
更新进度     已下载，等待维护窗口   12:00–13:00
安装条件     工位空闲 ✓    在途上传 1    暂不可安装
[检查更新]   [查看版本说明]   [确认安装]   [稍后提醒]   [诊断记录]
```

未满足安装条件时禁用确认按钮并显示具体原因。普通人员不能更改终端归属、手工替换包或绕过锁定。手动检查与后台检查走相同策略。

## 5. 更新流程和一致性

```mermaid
sequenceDiagram
    participant M as 管理平台
    participant C as WPF上位机
    participant U as 本机独立更新器
    M->>M: 审批版本和冻结名单，放行试点
    C->>M: 心跳与查询任务
    M-->>C: 本机任务、窗口、包清单
    C->>M: 确认任务并分段下载
    C->>C: 校验签名、摘要、空间，等待维护
    C->>C: 禁止开启新周期，完成当前业务和持久化
    C->>M: 申请短时安装许可
    alt 暂停、撤回、断网或现场条件变化
        C->>C: 放弃安装，安全退出维护状态
    else 许可有效且本地复核通过
        C->>U: 写入切换计划，交接更新锁
        C->>C: 安全停采，释放连接并退出
        U->>U: 确认旧进程退出，切换指针并启动候选版本
        alt 新版本健康检查通过
            U->>U: 提交新版本，记录成功
        else 启动失败或超时
            U->>U: 确认候选进程停止，恢复已验证旧版
        end
        U->>M: 持久化结果并补报
    end
```

### 5.1 状态、并发和撤回

- 任务状态依次为草稿、待审批、已发布、执行中、已结案。已发布和执行中可暂停或撤回。暂停阻止下一批及新许可，恢复前重新校验版本、名单、窗口和权限。
- 终端任务状态为 pending → acknowledged → downloading → downloaded → waiting → permitted → installing → verifying → succeeded。失败分为 failed、rolledBack、rollbackFailed。另有 skipped、cancelled、expired 和 unknown。离线、生产中、上传未落盘、非维护窗口均作为等待原因。
- 试点优先由管理员指定，覆盖实际使用的采集模式和关键工序。试点全部通过并观察完整生产周期后再人工放行。建议初值每批 10 台、同线同时停机 1 台。同一主备组互斥。首期出现安装失败、回滚或结果未知即暂停下一批。
- 许可发放是平台侧执行承诺点。发放前事务校验未撤回、终端未锁定、身份与版本匹配、任务在有效期和窗口内、批次已放行且有并发名额。多实例调度依赖数据库条件更新和唯一约束，不能仅依赖单进程内存锁。
- 许可建议有效 60 秒，只允许该终端、任务、尝试号和包摘要使用一次。发放后尽快切换，超时未启动需重新申请。撤回不能保证收回已签发且尚有效的许可，页面需列出可能已开始的终端。已知撤回时放弃未开始的切换，已经安装中的终端先完成恢复流程。
- 许可过期不代表机器已恢复生产。安装中断联或状态未知时保留停机名额，标记待核实，禁止靠超时直接给同线下一台放行。收到恢复运行的证据或人工核实后才释放。管理员主动回滚以旧的已签名版本创建独立任务，保留原任务历史。

### 5.2 本地目录和首次接入

```text
D:\StaticSealDetect\
  Launcher.exe              固定入口，启动已提交版本
  Updater\                  独立更新器，首期单独维护
  Versions\1.4.0\           已验证旧版
  Versions\1.5.0\           候选新版
  Data\Config\              现场 XML、INI 等
  Data\Database\            本地业务库，按实际部署盘点
  Data\Logs\                日志及日志库
  Data\UploadQueue\         业务上传持久化记录
  Data\Identity\            终端身份和受保护凭据
  Packages\                 临时下载和断点状态
  State\                    当前版本、上个已验证版本、切换日志和待回执
  Backup\                   迁移前备份和清单
```

1. 维护前盘点每种工序的实际启动路径、快捷方式、开机任务、数据目录、外部依赖、数据库类型、上传地址、PLC 点位数量和采集模式。把未知可写文件列入人工核对，不直接删除旧目录。
2. 在现场允许停机后备份，数据库采用一致性备份。先核对当前工作目录与程序目录，再迁移到固定数据根。处理 DBconfig.xml、SerialPortConfig.ini、其他运行配置及 `|BaseDir|` 的实际引用。远程共享库不复制、不自动还原。保留旧版原路径以便基础版接入失败时恢复。
3. 切换到固定 Launcher 入口，确认只有一个实例占用 PLC。用基础版恢复原配置并核验采集、点位、待传记录和上传目的地。完成终端登记后，再允许接收第一次 OTA。
4. 更新包只交付程序和运行依赖。发布端签署包含 appId、版本、目标架构、最低更新器版本、包大小、摘要、兼容范围的清单。客户端使用预置可信发布者验证，不能用包内自行提供的信任根。下载只允许授权地址，校验大小及 SHA-256，限制解压后总量和文件数，拒绝越界、链接与覆盖数据目录。
5. 更新时先在独立目录解压校验，旧程序仍可运行。进入维护并获得许可后，先持久化计划和上个已验证版本，确认旧进程退出后在同卷原子替换启动指针。启动器和更新器必须与 WPF 分离，避免替换运行中的文件。Windows 服务如负责调度，需单独设计交互会话启动方式，首期优先使用同一工位用户下的独立更新器。

### 5.3 不丢业务数据与恢复

| 节点 | 必须执行的操作 | 禁止行为 |
|---|---|---|
| 接收生产事件 | 生成稳定 eventId，按 eventId + destinationId 持久化报文、目标版本和状态，写入成功后再完成本地接收确认 | 仅写内存队列即确认 |
| 上传多目标 | MES、IoT 等分别记录确认结果。已成功目标不因其他目标失败而重传 | 整组无条件重试 |
| 上传超时 | 若目标支持幂等键则使用同一键重试。无法区分已收与未收时记 unknown，按回查或人工核对处理 | 宣称跨系统严格一次 |
| 停机前 | 先阻止新周期，完成当前周期，停止生产事件源，再排空或安全落盘，处理在途请求，确认设备连接释放 | 仅判断队列长度，或 3 秒后直接退出 |
| 更新与每日重启冲突 | 统一维护锁，定时重启请求合并或延后，退出失败时留在原版本并告警 | 两个进程同时读取、上传或写入设备 |
| 断电后 | Launcher 根据已落盘阶段恢复。切换前继续旧版，切换后未提交健康确认则优先恢复上个已验证版本 | 反复在两个版本间重启 |
| 健康检查 | 校验运行版本、配置可读、数据库可用、采集服务按实际模式初始化、待传记录可恢复。安装前正常的关键连接按工序规则复核 | 只看进程存活，或将平台短时断网直接视为安装失败 |
| 新版异常 | 在允许复原且无生产周期启动的条件下退出候选版、切回旧版、再次健康检查。回滚也失败则保持维护并告警 | 自动覆盖业务数据库或无限重试 |
| 已开始新生产周期 | 发现异常先暂停后续批次，在下一次安全窗口进行受控回滚 | 为回滚强行中断生产 |

**安全边界** 未证明现场允许暂停、无法阻止新产品进入或停采期间设备仍在产出且没有可核验缓存的工序，禁止无人值守安装。平台心跳和点位快照不能充当安全联锁。更新不自动写 PLC。现场需确认谁负责停线、谁确认复产、何种信号有效。

本地数据库采用前后版本均可读取的增量迁移。具有破坏性的结构变更须拆成专项维护，明确备份、恢复和数据对账方案。上位机当前现场库类型待盘点，不能假设各站统一使用 SQLite。

## 6. 接口契约 v1

### 6.1 约定

- 维护平台域名由环境配置，接口统一 HTTPS。设备资源前缀 `/api/v1/devices/{deviceId}`，下表以 D 表示。注册使用一次性注册码，之后使用设备专属凭据。设备身份校验必须与路径 deviceId 一致，管理员端复用现有应用登录与权限。接口路径与菜单均为新增提案。
- JSON 使用 camelCase。时间统一 UTC ISO 8601，界面按配置时区展示。维护窗口由平台换算为明确的起止时刻，采用前闭后开。多次窗口重新返回当前可用区间。终端时钟偏差无法评估时不自动安装。
- 成功返回 HTTP 200 和业务对象，无适用更新返回 `{"updateAvailable":false}`。异常返回非 2xx 及 `{"code":"TASK_PAUSED","message":"任务已暂停","requestId":"req-01"}`。设备协议独立于管理端通用返回包装。二进制下载为 200 或 206。
- 心跳默认 30 秒，约 90 秒未收到标为离线。启动、手动检查、心跳提示任务变更时查询，另每 60 秒随机错峰兜底。完整版本核对 30–60 分钟一次。PLC 点位快照同步可在二期按 10 秒独立调度。本地毫秒级采集周期不变。
- JSON 请求建议不超过 256 KiB，包与解压上限在产品配置和终端本地均有限制，取较小值。网络、429、5xx 按退避加抖动重试，尊重 Retry-After。401/403 停止相关操作并提示重新授权。409 重新查询任务，410 作废，422 修正参数。严禁日志输出注册码、凭据、完整带签名地址或现场数据库口令。

| 方法与路径 | 请求核心字段 | 返回与处理 |
|---|---|---|
| POST /api/v1/devices/register | registrationCode、installId、appId、currentVersion、architecture、updaterVersion | deviceId、设备凭据、工位归属、assignmentRevision、heartbeatSeconds。注册码一次使用，响应丢失按同一安装实例核验补发并吊销旧凭据 |
| POST D/heartbeat | bootId、seq、currentVersion、updaterVersion、collectionMode、productionStatus、pendingCount、inFlightCount、observedAt、activeTaskId | serverTime、assignmentRevision、taskRevision。旧序号不能覆盖新状态 |
| POST D/updates/check | 见样例 | 最多一个可执行任务，版本未匹配、未放行或终端无权获取时不提供包 |
| POST D/updates/{taskId}/ack | attemptId、releaseId、receivedAt | accepted，重复确认返回原结果 |
| GET D/updates/{taskId}/download | 设备鉴权、Range、If-Range | 包文件流、ETag、Content-Length。断点续传时校验同一摘要，重新鉴权 |
| POST D/updates/{taskId}/permit | attemptId、requestId、releaseId、sha256、currentVersion、assignmentRevision、localReady、observedAt | permitId、expiresAt、终端与版本绑定信息。相同请求重复返回原许可，过期后重新查询 |
| POST D/updates/results | taskId、attemptId、eventId、seq、status、actualVersion、occurredAt 等 | acceptedEventId、lastSeq。即使任务撤回也要接收已有尝试的最终事实，禁止重复触发安装 |

### 6.2 查询与回执样例

以下字段使用虚构标识和摘要占位，实际签名与摘要必须由发布流程生成。

```json
{
  "appId": "static-seal-detect",
  "currentVersion": "1.4.0",
  "architecture": "x64",
  "channel": "stable",
  "updaterVersion": "1.0.0",
  "assignmentRevision": 3,
  "collectionMode": "Hybrid",
  "productionStatus": "idle"
}
```

```json
{
  "updateAvailable": true,
  "taskId": "UPD-015",
  "attemptId": "ATT-001",
  "releaseId": "REL-150",
  "appId": "static-seal-detect",
  "version": "1.5.0",
  "policy": "optional",
  "installMode": "operatorConfirm",
  "windowStart": "2027-01-06T04:00:00Z",
  "windowEnd": "2027-01-06T05:00:00Z",
  "expiresAt": "2027-01-07T05:00:00Z",
  "packageUrl": "/api/v1/devices/IPC-001/updates/UPD-015/download",
  "sha256": "<64位十六进制摘要>",
  "sizeBytes": 125829120,
  "signedManifest": "<已签名的版本清单>",
  "requireInstallPermit": true,
  "releaseNotes": "修复静密封上传问题"
}
```

```json
{
  "taskId": "UPD-015",
  "attemptId": "ATT-001",
  "permitId": "PERMIT-001",
  "eventId": "EVT-008",
  "seq": 8,
  "status": "succeeded",
  "actualVersion": "1.5.0",
  "previousVersion": "1.4.0",
  "health": "passed",
  "occurredAt": "2027-01-06T04:08:00Z"
}
```

原方案中的 installed 表示文件已安装，仍须验证。双方建议统一为 verifying 和 succeeded 两步。failed 和 rolledBack 分别代表失败未发生切换、失败且已还原。失败回执包含 errorCode、可展示的脱敏 message 和实际运行版本。

平台生成 attemptId，同一目标重试必须创建新尝试号。上位机为每个状态事件生成稳定 eventId，按尝试号持久化递增 seq。重复回执返回原确认，乱序事件只补历史，不回退状态。异常关机后优先补报，不因为缺少服务器确认而再次执行已提交安装。心跳中实际版本与任务结果矛盾时，显示待核对。

### 6.3 管理端接口建议

统一前缀 `/api/maintenance`，由 Vue 管理端调用，设备凭据不得访问。

| 分组 | 主要操作 |
|---|---|
| terminals | GET 列表与明细，POST registration-codes、assign、lock、revoke。列表分页默认 30 |
| releases | POST 上传、校验、发布、禁用，GET 版本和签名检验结果。包存储与 SQL 分离 |
| tasks | POST preview、创建草稿、submit、approve、release-batch、pause、resume、withdraw。动作携带 revision 和幂等请求号 |
| targets | GET 终端执行记录及时间线，POST retry、reconcile。回滚使用新任务并关联原任务 |
| audits | GET 按操作者、终端、任务、时间查询，导出沿用权限过滤 |

## 7. 表结构与事务边界

### 7.1 平台 SQL Server

下表为逻辑设计，供后端建模评审。约定内部主键 bigint identity，外部标识独立唯一，时间 datetime2(3) UTC，版本与编码按字符串保存，包大小 bigint，摘要 char(64)，状态为受限枚举。除标注可空的字段外必填。写入初始化版本号、状态、创建时间。配置快照与错误文本限制大小，长 JSON 不参与高频查询。

| 表 | 核心字段 | 键和规则 |
|---|---|---|
| MaintenanceStation | stationCode、factoryCode、workshopCode、lineCode、processCode、displayName、enabled | stationCode 唯一，复用已有线体编码，按 lineCode + processCode 索引 |
| MaintenanceRegistration | codeDigest、stationId、expiresAt、usedAt?、issuedBy | codeDigest 唯一，单次原子消费 |
| MaintenanceTerminal | deviceId、installId、appId、name、currentVersion、architecture、updaterVersion、channel、assignmentRevision、locked、enabled | deviceId 唯一，appId + installId 唯一 |
| MaintenanceTerminalStation | terminalId、stationId | 联合唯一，同一终端可有多个工位 |
| MaintenanceCredential | terminalId、credentialId、secretDigest、issuedAt、expiresAt、revokedAt? | credentialId 唯一，校验凭据摘要，不保存可直接使用的明文 |
| MaintenanceHeartbeat | terminalId、bootId、seq、receivedAt、productionStatus、collectionMode、pendingCount、inFlightCount、activeTaskId? | terminalId 唯一，receivedAt 索引，每台只更新最新状态；异常变更记事件 |
| MaintenanceRelease | releaseId、appId、version、channel、architecture、minUpdaterVersion、sourceRange、packageId、signedManifest、status | releaseId 唯一，appId + version + architecture 唯一 |
| MaintenancePackage | storageKey、sha256、sizeBytes、signerId、verifiedAt?、createdBy | storageKey 唯一，sha256 索引。包不可变，仍在引用的回滚版本禁止清理 |
| MaintenanceUpdateTask | taskId、releaseId、filterJson、targetDigest、policyJson、windowStart、windowEnd、expiresAt、state、revision、createdBy、approvedBy?、originalTaskId? | taskId 唯一。审批与发布做版本条件更新 |
| MaintenanceUpdateBatch | taskId、batchNo、maxParallel、state、releasedAt? | taskId + batchNo 唯一 |
| MaintenanceUpdateTarget | taskId、terminalId、batchNo、stationSnapshot、assignmentRevision、fromVersion、state、active、waitReason?、lastSeq | taskId + terminalId 唯一。对 active=1 的 terminalId 建唯一筛选索引 |
| MaintenanceUpdateAttempt | attemptId、targetId、attemptNo、state、startedAt?、finishedAt?、actualVersion?、errorCode? | attemptId 唯一，targetId + attemptNo 唯一 |
| MaintenanceInstallPermit | permitId、attemptId、requestId、packageDigest、issuedAt、expiresAt、closedAt? | attemptId + requestId 唯一，未释放的停机占用单独核算 |
| MaintenanceCapacitySlot | scopeKey、slotNo、attemptId?、occupiedAt? | scopeKey + slotNo 唯一，按线体与主备组预建；跨范围按固定顺序一次申请，失败整笔回滚 |
| MaintenanceUpdateEvent | eventId、attemptId、seq、status、occurredAt、receivedAt、message? | eventId 唯一，attemptId + seq 唯一，事件追加保存 |
| MaintenanceAudit | actorId、action、resourceId、requestId、beforeJson?、afterJson?、createdAt | 按资源与时间检索，脱敏，只追加 |

数据库实施遵循后端 AGENTS.md。可空列同时配置 CLR 可空与 SqlSugar 的 IsNullable。旧表变更保留数据并支持重复初始化，隔离库验证新建、旧版升级、插入和重复执行。首期单一 appId 可在服务端配置，无需建立多产品市场。

### 7.2 上位机本地持久化

| 本地对象 | 保存内容 | 恢复规则 |
|---|---|---|
| TerminalIdentity | installId、deviceId、绑定修订、凭据安全存储引用 | 不随软件包覆盖，不随配置备份跨机复制 |
| BusinessOutbox | eventId、destinationId、原始报文、目标配置引用、状态、重试时间、确认时间 | 按事件与目标去重，保留原业务时间；向目标发送时再解析凭据 |
| UpdateJournal | attemptId、各阶段、候选与旧版、清单摘要、许可与本地提交标记 | 重启后先核对文件与进程，再决定恢复动作 |
| ResultOutbox | eventId、attemptId、seq、回执正文、确认状态 | 服务器确认后才清理，保留可重放的最终状态 |

业务发送和更新回执各自独立，日志清理不能删除未确认数据。磁盘不足时拒绝新升级并报警，不能为安装清除业务队列。

### 7.3 必须保持的事务边界

1. **注册** 同一事务消费注册码、建立身份及归属并记录审计。设备重装不允许自动抢占原身份。
2. **发布** 保存版本引用、筛选条件、目标快照、批次和审批记录。预览至提交期间权限、名单或包发生变化则整笔拒绝。
3. **许可** 校验任务和实际版本、占用所有相关停机名额、发放许可。许可重复请求不可重复占位。
4. **回执** 去重、追加事件、条件推进状态、更新实际版本和释放可释放名额。依据健康状态决定是否恢复批次。上位机离线时以本机日志确保最终补报。

## 8. 联调与验收清单

以下为待执行用例，未在生产工控机上验证。涉及停采、断电和损坏测试仅在隔离测试工位或模拟环境执行。

| 编号 | 场景与操作 | 预期结果 |
|---|---|---|
| T01 | 分别按第 3 节六种方式预览与发布 | 六份名单逐一相符，版本高、重复、锁定和排除原因可查 |
| T02 | 选中跨两页终端，取消其中一台，重复勾选同一实例的不同工位 | 排除生效，每个实例只执行一次，列明受影响工位 |
| T03 | W3 运维人员尝试发布到 W1，设备冒用其他 deviceId 下载 | 越权被拒绝，记录审计，不返回包或未授权资产信息 |
| T04 | 预览后新增终端，发布后有终端调线 | 发布前摘要改变需重审；发布后不扩名单，调线终端暂停待核对 |
| T05 | 相同任务重复提交，两名管理员同时发布到同一终端 | 相同请求返回原任务，不同任务冲突被阻止 |
| T06 | 上位机离线后恢复，分别处于窗口内、窗口外、任务过期 | 分别重新核验、等待、停止安装 |
| T07 | 中断下载后恢复，再测试篡改包、错误架构、无效签名、异常路径 | 正常包可续传，错误包全部拒绝，旧版正常采集 |
| T08 | 已下载后撤回任务，另测签发许可后撤回 | 未许可终端不能安装；已许可终端显示执行风险并跟踪最终结果 |
| T09 | 同线两台同时申请，第一台安装时失联 | 第二台拿不到名额，第一台被标记待核实 |
| T10 | 生产中、状态未知、任一关联工位忙、跨维护窗口 | 均不自动退出，显示等待原因。状态恢复后仍须复核 |
| T11 | MES 成功、IoT 超时，内存队列已空但仍有在途请求 | 成功目标不重发；未知目标按幂等或核查处理，安全条件不满足不得退出 |
| T12 | 09:00 自动重启与更新同时触发 | 同一时刻最多一个采集进程，不重复消费或启动旧版 |
| T13 | 分别在下载、切换前、切换后未确认时模拟断电 | 启动器能确定恢复路径，不丢配置、已落盘数据和回执 |
| T14 | 新版无法读配置或初始化关键服务，模拟旧版也启动失败 | 首先回切，二次失败保持维护且告警，不反复重启 |
| T15 | 回执重复、乱序、响应丢失、重启补报 | 不重复安装，最终版本和任务状态一致，可追踪所有尝试 |
| T16 | PLC、OpenProtocol、Hybrid 三种模式分别升级和回滚 | 模式、工位、连接、点位、业务目的地和凭据保留，采集及上传恢复 |
| T17 | 旧版从不同工作目录启动，数据库分别为本地和远程 | 基础版迁移后读取正确配置与数据库，不生成意外空库 |
| T18 | 灰度首台失败或回滚，后续批次有人申请许可 | 自动暂停，未复核不得继续放行 |
| T19 | 维护平台不可访问、凭据过期、设备时钟偏差 | 原业务继续，禁止新安装，提示原因并按类别恢复 |
| T20 | 多台同时下载，采集与业务上传保持负载 | 限速与错峰有效，按现场基线比较采集耗时、失败率、积压和带宽 |

## 9. 交付顺序与评审签字项

| 阶段 | 平台交付 | 上位机交付 | 进入下一阶段条件 |
|---|---|---|---|
| P0-A 基础接入 | 终端注册、授权、心跳、只读终端列表 | 固定数据目录、身份、心跳、队列落盘、安全退出 | 现场配置清单核对通过，断网重启不丢已落盘业务 |
| P0-B 单机闭环 | 版本仓库、签名验证、单台任务、许可、回执 | Launcher、Updater、下载、健康握手、回滚 | 测试机完成旧版→新版→旧版，断电与回执验证通过 |
| P0-C 定向及全量 | 工序和线体筛选、快照、审批、批次、暂停撤回、审计 | 维护窗口、现场确认、任务冲突提示、重启协调 | 不同采集模式试点通过，再逐线推广 |
| P1 运维扩展 | 自动策略、配置备份与比对、通知、点位监控 | 可选快照同步、稳定点位编码、受控配置恢复 | 单独评审配置版本、凭据隔离与恢复边界 |

### 开发前待确认

| 责任方 | 需要提供或决定 | 未确认时的默认处理 |
|---|---|---|
| 现场工艺 | 各工序空闲信号、禁止新周期方式、允许停采时长、复产责任人 | 只允许现场维护确认，不开启自动安装 |
| 现场设备 | 一台上位机是否服务多个工位、主备关系、原程序与 update.exe 的实际部署方式 | 按整实例处理；影响范围不明的终端先排除 |
| 运维 | 维护平台 HTTPS 地址与证书、现场账号权限、包存储、签名责任人、维护窗口 | 只做隔离环境联调，不发布生产包 |
| 上位机开发 | 现有数据库与可写目录、上传确认语义、PLC 缓存与断电恢复能力 | 无法证明安全停机则阻止安装 |
| 平台开发 | 线体、工序字典来源，角色范围，全量审批人，试点终端 | 全厂发布默认关闭，先做单机验证 |
| 双方 | 第一批基础版与目标版、兼容矩阵、回滚演练、记录保留期限 | 使用测试数据和测试包，未确认回执不得清理 |

**评审通过的最小标准** 双方能用同一份示例清单算出相同的目标终端，能说清每次安装由谁授权、何时允许停机、失败时哪个版本接管，以及如何核对未上传数据。先在一台隔离工控机走通闭环，再开展现场试点。
