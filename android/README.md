# Android 元素服务

此 APK 提供可交互窗口列表、按页采集元素树、点位查询、定位校验和元素动作。桌面端通过已授权的 ADB 通道请求操作，画面和投屏会话由桌面端单独管理。

## 构建与启用

安装 JDK 17、Android SDK 平台 36 和 SDK Build-Tools 35.0.0。在 `android` 目录运行 `./gradlew :app:assembleDebug`。Windows 使用 `.\gradlew.bat :app:assembleDebug`。APK 位于 `app/build/outputs/apk/debug/app-debug.apk`，最低支持 Android 8.0（API 26）。

安装后打开「同屏元素服务」，进入系统无障碍设置并手动启用服务，然后切回想检查的应用。它在无障碍服务连接后打开 `androidmirroring.elements` 本地抽象套接字，只接受系统标识为 ADB shell（UID 2000）的对端。桌面程序通过目标设备的 `adb forward` 在本机建立回环连接。禁用服务会关闭监听和现有连接。不同设备的 SELinux 行为需要实机确认。

## 本地协议

每条请求和响应为一行 UTF-8 JSON，以换行结束。请求大小上限为 64 KiB。请求携带 `requestId` 和 `operation`，响应携带原 `requestId`、`ok`、`result` 和 `error`。成功时 `error` 为 `null`，失败时 `result` 为 `null`，`error` 为带错误码前缀的诊断字符串。

| 操作 | 请求字段 | 成功结果 |
| --- | --- | --- |
| `ping` | 无额外字段 | `protocolVersion: 2`，支持关系定位的版本另返回 `supportsRelatedLocators: true` |
| `listWindows` | 无额外字段 | `windows`，每项含 `windowId`、`displayId`、`type`、`layer`、`title`、`active`、`focused`、`bounds`，可选 `packageName` |
| `beginCapture` | 可选 `windowId`、`displayId`、`rootPath`、`includeLayoutNodes` | 活动窗口或所选窗口的元素树首页和采集状态 |
| `readCapture` | `snapshotId`、`cursor` | 后续元素树页，可重试刚读取的一页 |
| `cancelCapture` | `snapshotId` | `cancelled` |
| `getNodeDetails` | `windowId`、`path`，可选 `displayId`、`revision` | 当前元素 `node` 和窗口 `revision` |
| `verifyLocator` | `selector`、`windowId`，可选 `displayId`、`snapshotId` | 所选窗口或采集子树中的可见匹配数和最多 12 个候选。读取不完整时返回 `truncated: true` |
| `getElementsAtPoint` | 归一化屏幕坐标 `x`、`y`，均为大于等于 `0` 且小于 `1` 的数值。可选 `windowId`、`displayId`，工作流可传 `workflow: true` | 元素树字段、`hitNodeIndices`、`hitSearchComplete`，工作流另返回 `workflowAnchorTexts` |
| `getLauncherApps` | 点位查询返回的 `packageName` 和 `windowId` | 当前 Android 用户的可启动应用 `apps`，每项包含 `packageName` 和 `label` |
| `resolveClick` | `selector`，可选 `anchorText`、`allowClickableAncestor` 和预期窗口 `packageName`、`windowId` | 整窗点击匹配数量和候选 |
| `resolveElement` | `selector` 和 `action`，支持 `setText`、`waitElement`、`swipe`，可选预期窗口 `packageName`、`windowId` | 完整扫描结果 `matchedCount`，唯一时返回目标节点 |
| `resolveWorkflowCandidates` | `packageName`、`windowId`、`action`、`expectedTarget` 和最多 5 项 `candidates` | 同次整窗扫描确认的 `candidateIndex` 与唯一目标，无法确认时索引为 `-1` |
| `resolveRelated` | `selector`、`action`、`relations`，可选 `scope`、`packageName`、`windowId`、`displayId` | 关系定位结果 `matchedCount`、可执行数量 `eligibleCount` 和最多 12 个候选节点，指定范围时另返回 `scopeMatchCount` |
| `performRelated` | 同关系查询，另需窗口身份和含边界的 `expectedTarget`，输入动作携带 `text` | 重新核对前景窗口和唯一目标后返回 `performed` |
| `performElementAction` | `packageName`、`windowId`、`selector`、`expectedTarget`、`action`，`setText` 另带 `text`，通用动作可带 `displayId` | `performed` |

元素记录提供 `index`、`parentIndex`、`resourceId`、`text`、`contentDescription`、`className`、`bounds`、`clickable`、`longClickable`、`editable`、`scrollable` 和 `enabled`。根节点的 `parentIndex` 为 `-1`。`bounds` 包含屏幕坐标 `left`、`top`、`right` 和 `bottom`。密码元素的文本及内容描述为空字符串，超长字符串也按空值返回，以免截断后成为无效定位条件。

协议版本 2 需要桌面端与元素服务同时更新。`getLauncherApps` 只接受当前桌面启动器窗口，采集期间窗口变化时返回 `[STALE_WINDOW]`。

设备同一时间保留一组采集进度和最后返回的一页。每页最多 128 个节点和约 512 KiB。采集页携带由 32 位十六进制字符组成的 `snapshotId`。存在 `nextCursor` 时继续读下一页；采集结束后，`truncated` 表示有部分分支未能读取。可用 `unreadableChildren`、`depthLimitedBranches`、`captureLimitReached` 查看原因。一次采集最多读取 8192 个节点，采集数据上限 16 MiB，快照从创建起有效 30 秒。窗口、滚动位置或结构变化后返回 `[SNAPSHOT_EXPIRED]`。

`scopeRootPath` 是从窗口根出发的子节点序号路径，默认空数组。采集、点位和核验节点提供 `path`、`childSlot`、`childCount` 和 `layoutOnly`。完整采集始终保留 Android 提供的原始父子关系，桌面可通过 `layoutOnly` 决定展示哪些节点。`revision` 是窗口结构变更的代次，可用于比对子树采集和已有结构。

| 类型 | 字段 |
| --- | --- |
| 状态 | `visibleToUser`、`focusable`、`focused`、`accessibilityFocused`、`selected`、`checkable`、`checked`、`password`、`heading`。`checked` 仅在可勾选且能确认选中或未选中时返回。 |
| 语义与输入 | `hintText`、`inputLabel`、`inputType`、`maxTextLength`、`drawingOrder`、`stateDescription`、`paneTitle`、`tooltipText`、`errorText`。`drawingOrder` 用于比较同级节点。 |
| 集合与范围 | `rangeMin`、`rangeMax`、`rangeCurrent`、`collectionRowCount`、`collectionColumnCount`、`rowIndex`、`columnIndex`、`rowSpan`、`columnSpan`。行列索引从 `0` 开始。 |
| 操作 | `actions` 为最多 16 个 `{id, label}` 对象，标签超过 128 字符或不可读时为 `null`。这些操作用于展示，执行接口仅接受已有动作名称。 |

密码或 Android 标记为敏感的节点会单独标记 `sensitive`，文本和内容说明为空，省略提示、输入标签和范围值，动作仅返回 ID 和空标签。

树级 `capturedAtUnixMs` 是手机在采集开始时的 Unix 毫秒。可确认显示屏时返回 Android 逻辑显示屏 ID `displayId`。`screenWidth` 和 `screenHeight` 为 `bounds` 所在屏幕当前方向下的逻辑像素大小，`rotation` 使用 Android 的 `0`、`1`、`2`、`3`，依次对应 `0°`、`90°`、`180°`、`270°`。采集期间屏幕方向或尺寸发生变化时，快照失效。

完整树和按点结果均以 `supportsPointQuery: true` 表明支持只读选点。按点查询将坐标转换为逻辑屏幕像素，排除点位落在有效祖先边界之外的节点、反向边界分支和不可见候选。`hitNodeIndices` 按候选优先级排列，引用 `nodes` 中的序号，`nodes` 同时保留其祖先路径。按点扫描独立于完整树的节点限制，最多返回 12 个候选，尺寸截断也会设置 `truncated`。结果为空且 `hitSearchComplete: true` 表示没有命中，`false` 表示读取超出预算，此时返回空候选。无法确认屏幕坐标时返回 `[SCREEN_GEOMETRY_UNAVAILABLE]`，采集期间窗口或屏幕方向变化时返回 `[STALE_WINDOW]`。

元素服务 0.6.0 为工作流提供前景分支点选和完整定位核验。`workflow: true` 只返回同一命中分支，能识别列表行时附带同行标题候选。标题可用于 `resolveClick`，须在当前窗口内验证唯一。工作流输入附带 `expectedTarget` 时，手机会在执行前重新核对唯一目标及其边界。

元素服务 0.7.0 将点位采集和候选核验放在同一条连接上，支持在一次整窗扫描中验证多个候选。启用无障碍服务后，手机通过带运行通知的前台服务维持元素连接。系统限制后台启动时，可在手机上打开「同屏元素服务」恢复连接。关闭无障碍服务会同时关闭元素连接。

元素服务 0.10.0 支持关系定位。每条关系提供 `kind`、锚点 `selector`、`depth` 和可选 `container`。同一目标须同时满足全部关系，局部锚点可与其他容器中的控件重名。父子、祖先后代、同级和相邻同级以 Android 节点树为准。容器及空间关系须指定容器选择器，或使用唯一的 `scope`。上方、下方描述锚点相对目标的位置，两者须同容器且水平方向有重叠。

范围选择器带完整 `resourceId` 时，服务先用 Android 的资源 ID 查询核对唯一范围及其真实路径，再读取该范围的子树。无法用资源 ID 确认范围时按窗口扫描。

读不完整时返回 `truncated: true`，匹配数和候选不参与动作。只有一个匹配目标且当前支持动作时才能执行关系点击或输入。工作流点选可使用 `includeRelatedCandidates: true` 查看更多手选候选，自动定位继续只用 `workflowFrontHitIndices`。

选择器支持 `resourceId`、`text`、`contentDescription`、`className`、`inputLabel` 和 `bounds`。每个提供的非空条件都须精确匹配。动作名支持 `click`、`longClick`、`setText`、`scrollForward` 和 `scrollBackward`。执行前重新核验前景窗口、唯一目标和已确认的边界。出现 `[TIMEOUT]` 时应先核实前台状态，超时的请求可能已经开始处理。

元素服务 0.10.2 的握手返回 `supportsKeyboardDismissal: true`。输入请求启用 `dismissKeyboardAfterInput` 后返回短期 `keyboardInputId`。通过 `completeInputKeyboard` 核验原输入框和键盘状态，直到返回 `complete`。

未提供 `keyboardDismissSelector` 时仅处理系统键盘。应用数字键盘需配置同一窗口上唯一可点击的专用收起控件，服务根据其可见状态判断是否需要收起，并再次核验输入值。

元素服务 0.10.3 的握手返回 `supportsTargetReadiness: true`。定位请求携带 `checkTargetReady: true` 后，唯一且可操作的前景目标会返回节点 `path` 和顶层 `readyTargetKey`。就绪点击和输入须携带 `expectedPath` 和 `expectedReadyTargetKey`，由手机在动作前复核。容器滑动可随查询提交 `swipeTrack` 的起终点，核对轨迹的起点、中点和终点均处于容器的前景分支。

元素服务 0.10.4 的握手返回 `supportsWorkflowPopups: true`。`observeWorkflowPopup` 接收目标 `packageName`、可选 `expectedPageWindowId` 和当前启用的 `rules`。每条规则包含 `id`、弹窗选择器 `popup` 和关闭控件选择器 `dismiss`。观察结果包含当前 `activePackage`、原页面 `page` 和识别到的 `popup`。弹窗和页面的 `key` 用于后续复核，`popup.ruleId` 为空时由桌面端转人工处理。

匹配规则的弹窗返回 `popup.scopePath`。路径由从当前窗口根节点开始的零基子节点索引组成，弹窗占据整个窗口时为空数组。未知弹窗的 `scopePath` 为 `null`。

`page.key` 使用窗口身份与少量可见的浅层结构，包括资源 ID、控件类名及无障碍面板标题。采样跳过同窗口的弹窗分支和列表、网页中的动态条目，也不读取普通文本或输入内容。`page.hasStructure` 为 `false` 时只能核对窗口身份，页面恢复须保留待人工确认。

`dismissWorkflowPopup` 还须携带 `popupKey` 和 `ruleId`。服务只会点击目标应用弹窗内唯一、可见且处于前景的关闭控件，返回 `performed: true`。关闭控件应提供关闭、取消或稍后等明确语义。系统窗口、其他应用窗口以及无法确认规则或按钮的弹窗保留为待人工处理。未执行点击时返回 `[TARGET_NOT_READY]`。请求超时或断开时须核实结果。

个别系统仅报告最上层的独立对话框。此时观察结果可以同时返回 `popup` 和 `page: null`。命中规则的弹窗仍可关闭，关闭前须复核弹窗标识、规则和控件前景状态。桌面端随后重新采集原页面。
