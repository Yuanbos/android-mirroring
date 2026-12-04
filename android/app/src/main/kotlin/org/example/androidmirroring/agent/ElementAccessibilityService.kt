package org.example.androidmirroring.agent

import android.accessibilityservice.AccessibilityService
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Point
import android.graphics.Rect
import android.graphics.Region
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import android.view.Display
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityWindowInfo
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.util.UUID

@Suppress("DEPRECATION")
class ElementAccessibilityService : AccessibilityService() {
    private val handler = Handler(Looper.getMainLooper())
    private var socketServer: ElementSocketServer? = null
    private var capture: Capture? = null
    private val captureTimeout = Runnable { capture = null }
    private var locatorPreview: LocatorPreview? = null
    private val locatorPreviewTimeout = Runnable { locatorPreview = null }
    private var keyboardInput: KeyboardInput? = null
    private val keyboardInputTimeout = Runnable { releaseKeyboardInput() }
    private var revisionSequence = System.currentTimeMillis() * 1024
    private var allWindowsRevision = revisionSequence
    private val windowRevisions = HashMap<Int, Long>()

    override fun onServiceConnected() {
        super.onServiceConnected()
        stopSocketServer()
        try {
            socketServer = ElementSocketServer(handler, ::handleRequest) { closed ->
                if (socketServer === closed) stopSocketServer()
            }.also { it.start() }
            ElementConnectionService.setSocketConnected(this, true)
        } catch (error: IOException) {
            Log.e(TAG, "无法启动本地元素服务", error)
        }
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        if (event == null) return
        val windowId = event.windowId
        when (event.eventType) {
            AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED, AccessibilityEvent.TYPE_WINDOWS_CHANGED -> {
                allWindowsRevision = ++revisionSequence
                windowRevisions.clear()
            }
            AccessibilityEvent.TYPE_VIEW_SCROLLED, AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED -> {
                val change = event.contentChangeTypes
                if (event.eventType == AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED &&
                    change != 0 && change and AccessibilityEvent.CONTENT_CHANGE_TYPE_SUBTREE == 0) return
                if (windowId < 0 || windowRevisions.size >= 64 && windowId !in windowRevisions) {
                    allWindowsRevision = ++revisionSequence
                    windowRevisions.clear()
                } else {
                    windowRevisions[windowId] = ++revisionSequence
                }
            }
        }
    }

    override fun onInterrupt() = Unit

    override fun onUnbind(intent: Intent?): Boolean {
        stopSocketServer()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        stopSocketServer()
        super.onDestroy()
    }

    private fun stopSocketServer() {
        val server = socketServer
        socketServer = null
        server?.close()
        releaseCapture()
        releaseLocatorPreview()
        releaseKeyboardInput()
        ElementConnectionService.setSocketConnected(this, false)
    }

    private fun handleRequest(operation: String, request: JSONObject, checkActive: () -> Unit): JSONObject = when (operation) {
        "listWindows" -> listWindows(checkActive)
        "beginCapture" -> beginCapture(request, checkActive)
        "readCapture" -> readCapture(request, checkActive)
        "cancelCapture" -> cancelCapture(request)
        "getNodeDetails" -> getNodeDetails(request, checkActive)
        "verifyLocator" -> verifyLocator(request, checkActive)
        "resolveRelated" -> resolveRelated(request, checkActive)
        "performRelated" -> resolveRelated(request, checkActive, perform = true)
        "getElementsAtPoint" -> getElementsAtPoint(request, checkActive)
        "getLauncherApps" -> getLauncherApps(request, checkActive)
        "resolveClick" -> resolveClick(request, checkActive)
        "resolveElement" -> resolveElement(request, checkActive)
        "readLocatorCandidates" -> readLocatorCandidates(request, checkActive)
        "resolveWorkflowCandidates" -> resolveWorkflowCandidates(request, checkActive)
        "performElementAction" -> performElementAction(request, checkActive)
        "completeInputKeyboard" -> completeInputKeyboard(request, checkActive)
        "observeWorkflowPopup" -> workflowPopup(request, checkActive)
        "dismissWorkflowPopup" -> workflowPopup(request, checkActive, dismiss = true)
        else -> throw ElementRequestException("INVALID_OPERATION", "不支持该操作")
    }

    private fun listWindows(checkActive: () -> Unit): JSONObject = withListedWindows { displays ->
        val result = JSONArray()
        for ((displayId, entries) in displays) {
            for (window in entries) {
                checkActive()
                if (result.length() >= MAX_LISTED_WINDOWS) {
                    throw ElementRequestException("WINDOW_LIMIT", "系统返回的窗口过多，无法完整列出")
                }
                val root = window.root
                val entry = try {
                    JSONObject().put("windowId", window.id).put("displayId", displayId)
                        .put("type", window.type).put("layer", window.layer)
                        .put("title", window.title.optionalText().takeUnless { root?.hasProtectedText() == true }.orEmpty())
                        .put("active", window.isActive).put("focused", window.isFocused)
                        .put("bounds", Rect().also(window::getBoundsInScreen).toJson())
                        .put("packageName", root?.packageName.optionalText())
                } finally {
                    root?.recycle()
                }
                result.put(entry)
            }
        }
        JSONObject().put("windows", result)
    }

    private fun beginCapture(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val windowId = request.optionalIndex("windowId")
        val displayId = request.optionalIndex("displayId")
        val rootPath = request.optionalPath("rootPath")
        val requireForeground = request.optionalBoolean("requireForeground")
        request.optionalBoolean("includeLayoutNodes")
        return withWindowRoot(windowId, displayId, foreground = requireForeground) { root, selectedDisplay ->
            val screen = getSystemService(DisplayManager::class.java)?.getDisplay(selectedDisplay)?.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认所选窗口的屏幕坐标")
            val next = Capture(
                UUID.randomUUID().toString().replace("-", ""), root.packageName.toString(), root.windowId,
                selectedDisplay, screen, revisionFor(root.windowId), SystemClock.elapsedRealtime(),
                System.currentTimeMillis(), rootPath, requireForeground,
            )
            val result = capturePage(next, root, 0, checkActive)
            releaseCapture()
            capture = next
            handler.postDelayed(captureTimeout, CAPTURE_TTL_MS)
            result
        }
    }

    private fun readCapture(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val current = requireCapture(request.requiredSnapshotId())
        val cursor = request.requiredInteger("cursor")
        if (cursor != current.lastCursor && cursor != current.nextCursor) {
            throw ElementRequestException("INVALID_CURSOR", "仅可读取下一页或重试刚返回的一页")
        }
        return withWindowRoot(current.windowId, current.displayId, foreground = current.requireForeground) { root, _ ->
            current.requireStable(root)
            if (cursor == current.lastCursor) current.lastPage!! else capturePage(current, root, cursor, checkActive)
        }
    }

    private fun cancelCapture(request: JSONObject): JSONObject {
        val cancelled = capture?.id == request.requiredSnapshotId()
        if (cancelled) releaseCapture()
        return JSONObject().put("cancelled", cancelled)
    }

    private fun getNodeDetails(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val windowId = request.optionalIndex("windowId")
            ?: throw ElementRequestException("BAD_REQUEST", "元素精查必须指定窗口 ID")
        val displayId = request.optionalIndex("displayId")
        val requireForeground = request.optionalBoolean("requireForeground")
        if (request.isNull("path")) throw ElementRequestException("BAD_REQUEST", "元素精查必须提供路径")
        val path = request.optionalPath("path")
        val expectedRevision = when (val value = request.opt("revision")) {
            null, JSONObject.NULL -> null
            is Int -> value.toLong()
            is Long -> value
            else -> throw ElementRequestException("BAD_REQUEST", "窗口代次必须为整数")
        }
        return withWindowRoot(windowId, displayId, foreground = requireForeground) { root, selectedDisplay ->
            val revision = revisionFor(windowId)
            if (expectedRevision != null && expectedRevision != revision) captureExpired()
            val node = withNodePath(root, path, checkActive) {
                it.toCaptureJson(0, -1, path.lastOrNull() ?: -1, path)
            }
            checkActive()
            withWindowRoot(windowId, selectedDisplay, foreground = requireForeground) { confirmed, _ ->
                if (confirmed.packageName.toString() != root.packageName.toString() || revisionFor(windowId) != revision) {
                    captureExpired()
                }
            }
            JSONObject().put("node", node).put("revision", revision)
        }
    }

    private fun requireCapture(id: String): Capture {
        val current = capture
        if (current?.id != id || current.revision != revisionFor(current.windowId)) captureExpired()
        return current
    }

    private fun releaseCapture() {
        handler.removeCallbacks(captureTimeout)
        capture = null
    }

    private fun revisionFor(windowId: Int) = windowRevisions[windowId] ?: allWindowsRevision

    private fun Capture.requireStable(root: AccessibilityNodeInfo) {
        val current = getSystemService(DisplayManager::class.java)?.getDisplay(displayId)?.screenGeometry()
        if (this.windowId != root.windowId || packageName != root.packageName.toString() ||
            revisionFor(windowId) != revision || screen != current) captureExpired()
    }

    private fun captureExpired(): Nothing = throw ElementRequestException("SNAPSHOT_EXPIRED", "窗口结构、滚动位置或显示屏已变化，请重新采集元素")

    private fun releaseLocatorPreview() {
        handler.removeCallbacks(locatorPreviewTimeout)
        locatorPreview = null
    }

    private data class LocatorIdentity(
        val source: Int, val bounds: Rect, val className: String?, val resourceId: String?, val uniqueId: String?,
    ) {
        fun matches(node: AccessibilityNodeInfo): Boolean = node.isVisibleToUser && source == node.hashCode() &&
            bounds == node.bounds() && className == node.className?.toString() && resourceId == node.viewIdResourceName &&
            uniqueId == node.captureUniqueId()
    }

    private fun AccessibilityNodeInfo.locatorIdentity(bounds: Rect = bounds()) =
        LocatorIdentity(hashCode(), bounds, className?.toString(), viewIdResourceName, captureUniqueId())

    private data class LocatorCandidate(val index: Int, val parent: Int, val path: List<Int>, val identity: LocatorIdentity)

    private data class LocatorPreview(
        val id: String, val packageName: String, val windowId: Int, val displayId: Int, val screen: ScreenGeometry,
        val revision: Long, val result: JSONObject, val candidates: List<LocatorCandidate>,
    )

    private fun locatorPreviewExpired(): Nothing =
        throw ElementRequestException("SNAPSHOT_EXPIRED", "候选列表已过期或页面已变化，请重新验证定位")

    private fun startLocatorPreview(
        root: AccessibilityNodeInfo, displayId: Int, screen: ScreenGeometry, revision: Long,
        result: JSONObject, candidates: List<LocatorCandidate>, checkActive: () -> Unit,
    ): JSONObject {
        releaseLocatorPreview()
        val preview = LocatorPreview(UUID.randomUUID().toString().replace("-", ""), root.packageName.toString(), root.windowId,
            displayId, screen, revision, result, candidates)
        val page = locatorPreviewPage(preview, root, 0, checkActive)
        // 只保存页外节点的路径和身份，不持有系统节点，也不保存执行凭据。
        if (candidates.size > MAX_CLICK_PREVIEWS) {
            locatorPreview = preview
            handler.postDelayed(locatorPreviewTimeout, CAPTURE_TTL_MS)
        }
        return page
    }

    private fun readLocatorCandidates(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val id = request.requiredSnapshotId()
        val cursor = request.requiredInteger("cursor")
        val preview = locatorPreview?.takeIf { it.id == id } ?: locatorPreviewExpired()
        if (cursor !in 1..((preview.candidates.size - 1) / MAX_CLICK_PREVIEWS)) {
            throw ElementRequestException("INVALID_CURSOR", "候选分页游标无效")
        }
        try {
            return withWindowRoot(preview.windowId, preview.displayId, foreground = true) { root, _ ->
                locatorPreviewPage(preview, root, cursor, checkActive)
            }
        } catch (error: ElementRequestException) {
            if (error.code !in setOf("NODE_UNAVAILABLE", "WINDOW_UNAVAILABLE", "WINDOW_NOT_FOREGROUND", "SNAPSHOT_EXPIRED")) throw error
            releaseLocatorPreview()
            locatorPreviewExpired()
        }
    }

    private fun locatorPreviewPage(
        preview: LocatorPreview, root: AccessibilityNodeInfo, cursor: Int, checkActive: () -> Unit,
    ): JSONObject {
        fun requireStable() {
            checkActive()
            if (root.windowId != preview.windowId || root.packageName.toString() != preview.packageName ||
                revisionFor(preview.windowId) != preview.revision ||
                getSystemService(DisplayManager::class.java)?.getDisplay(preview.displayId)?.screenGeometry() != preview.screen) {
                locatorPreviewExpired()
            }
        }
        requireStable()
        val output = JSONArray()
        val start = cursor * MAX_CLICK_PREVIEWS
        val end = minOf(start + MAX_CLICK_PREVIEWS, preview.candidates.size)
        for (candidate in preview.candidates.subList(start, end)) {
            withNodePath(root, candidate.path, checkActive) { node ->
                if (!candidate.identity.matches(node)) locatorPreviewExpired()
                output.put(node.toCaptureJson(candidate.index, candidate.parent, candidate.path.lastOrNull() ?: -1, candidate.path))
            }
        }
        requireStable()
        return JSONObject(preview.result.toString()).put("nodes", output)
            .put("candidateCount", preview.candidates.size)
            .put("candidateSnapshotId", preview.id.takeIf { preview.candidates.size > MAX_CLICK_PREVIEWS })
            .put("nextCandidateCursor", if (end < preview.candidates.size) cursor + 1 else JSONObject.NULL)
    }

    private class Capture(
        val id: String, val packageName: String, val windowId: Int, val displayId: Int, val screen: ScreenGeometry,
        val revision: Long, val startedAt: Long, val capturedAt: Long, val rootPath: List<Int>,
        val requireForeground: Boolean,
    ) {
        var progress = CaptureProgress()
        var nextCursor: Int? = 0
        var lastCursor = -1
        var lastPage: JSONObject? = null
    }

    private data class CaptureProgress(
        val branches: MutableList<CaptureBranch> = ArrayList(),
        var emitted: Int = 0, var reads: Int = 0, var bytes: Int = 0,
        var unreadable: Int = 0, var depthLimited: Int = 0, var limited: Boolean = false,
    )

    private data class CaptureBranch(
        val slot: Int, val nodeIndex: Int, val childCount: Int, val bounds: Rect,
        val className: String, val resourceId: String, val uniqueId: String?, var nextChild: Int = 0,
    ) {
        fun matches(node: AccessibilityNodeInfo): Boolean =
            node.childCount == childCount && node.bounds() == bounds && node.className.stringValue() == className &&
                node.viewIdResourceName.stringValue() == resourceId && node.captureUniqueId() == uniqueId
    }

    private fun capturePage(
        current: Capture, root: AccessibilityNodeInfo, cursor: Int, checkActive: () -> Unit,
    ): JSONObject = withNodePath(root, current.rootPath, checkActive) { subtree ->
        val started = SystemClock.elapsedRealtime()
        val output = JSONArray()
        // 页生成前复制游标，只有成功返回才提交，超时后可安全重试。
        val progress = current.progress.copy(branches = current.progress.branches.map { it.copy() }.toMutableList())
        val branchPath = current.rootPath.toMutableList()
        val stack = arrayListOf(subtree)
        var pageBytes = 0
        var pageReads = 0

        fun enter(node: AccessibilityNodeInfo, slot: Int): Boolean {
            val parentIndex = progress.branches.lastOrNull()?.nodeIndex ?: -1
            // 布局节点也保留实际父子关系，桌面端可以按标记筛选展示。
            val entry = node.toCaptureJson(progress.emitted, parentIndex, slot, branchPath)
            val bytes = entry.utf8Size() + 1
            if (progress.bytes + bytes > MAX_CAPTURE_BYTES) {
                progress.limited = true
                return false
            }
            if (pageBytes + bytes > CAPTURE_PAGE_BYTES) return false
            output.put(entry)
            val index = progress.emitted++
            progress.bytes += bytes
            pageBytes += bytes
            progress.branches.add(CaptureBranch(slot, index, node.childCount, node.bounds(),
                node.className.stringValue(), node.viewIdResourceName.stringValue(), node.captureUniqueId()))
            return true
        }

        try {
            if (cursor == 0) {
                enter(subtree, current.rootPath.lastOrNull() ?: -1)
            } else {
                for ((depth, branch) in progress.branches.withIndex()) {
                    checkActive()
                    if (depth > 0) {
                        val node = stack.last().getChild(branch.slot) ?: captureExpired()
                        stack.add(node)
                        branchPath.add(branch.slot)
                    }
                    if (!branch.matches(stack.last())) captureExpired()
                }
            }
            while (progress.branches.isNotEmpty() && !progress.limited) {
                checkActive()
                val branch = progress.branches.last()
                if (branch.nextChild >= branch.childCount) {
                    progress.branches.removeAt(progress.branches.lastIndex)
                    if (stack.size > 1) {
                        stack.removeAt(stack.lastIndex).recycle()
                        branchPath.removeAt(branchPath.lastIndex)
                    }
                    continue
                }
                if (stack.size > MAX_CAPTURE_DEPTH || branchPath.size >= MAX_NODE_PATH) {
                    progress.depthLimited = (progress.depthLimited.toLong() + branch.childCount - branch.nextChild)
                        .coerceAtMost(Int.MAX_VALUE.toLong()).toInt()
                    branch.nextChild = branch.childCount
                    continue
                }
                val now = SystemClock.elapsedRealtime()
                if (progress.emitted >= MAX_CAPTURE_NODES || progress.reads >= MAX_CAPTURE_READS ||
                    now - current.startedAt >= CAPTURE_TIME_MS || cursor + 1 >= MAX_CAPTURE_PAGES) {
                    progress.limited = true
                    break
                }
                if (output.length() >= CAPTURE_PAGE_NODES || pageReads >= CAPTURE_PAGE_READS ||
                    pageReads > 0 && now - started >= CAPTURE_PAGE_MS) break
                val slot = branch.nextChild
                pageReads++
                progress.reads++
                val child = stack.last().getChild(slot)
                if (child == null) {
                    progress.unreadable++
                    branch.nextChild++
                    continue
                }
                branchPath.add(slot)
                var entered = false
                try {
                    entered = enter(child, slot)
                    if (!entered) break
                    branch.nextChild++
                    stack.add(child)
                } finally {
                    if (!entered) {
                        branchPath.removeAt(branchPath.lastIndex)
                        child.recycle()
                    }
                }
            }
        } finally {
            for (index in stack.lastIndex downTo 1) stack[index].recycle()
        }

        current.requireStable(root)
        checkActive()
        val next = (cursor + 1).takeIf { !progress.limited && progress.branches.isNotEmpty() }
        val page = root.treeResult(current.displayId, current.screen, output)
            .put("capturedAtUnixMs", current.capturedAt).put("revision", current.revision)
            .put("snapshotId", current.id).put("nextCursor", next)
            .put("scopeRootPath", JSONArray(current.rootPath))
            .put("unreadableChildren", progress.unreadable).put("depthLimitedBranches", progress.depthLimited)
            .put("captureLimitReached", progress.limited)
            .put("truncated", next != null || progress.limited || progress.unreadable > 0 || progress.depthLimited > 0)
        current.progress = progress
        current.nextCursor = next
        current.lastCursor = cursor
        current.lastPage = page
        page
    }

    private fun verifyLocator(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val selector = Selector.parse(request.optJSONObject("selector"))
        val windowId = request.optionalIndex("windowId")
            ?: throw ElementRequestException("BAD_REQUEST", "定位核验必须指定窗口 ID")
        val displayId = request.optionalIndex("displayId")
        val snapshot = if (request.isNull("snapshotId")) null else requireCapture(request.requiredSnapshotId())
        if (snapshot != null && (snapshot.windowId != windowId || displayId != null && displayId != snapshot.displayId)) {
            captureExpired()
        }
        val requireForeground = snapshot?.requireForeground == true
        return withWindowRoot(windowId, snapshot?.displayId ?: displayId, foreground = requireForeground) { root, selectedDisplay ->
            snapshot?.requireStable(root)
            val displays = getSystemService(DisplayManager::class.java)
            val display = displays?.getDisplay(selectedDisplay)
            val screen = display?.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认所选窗口的屏幕坐标")
            val revision = revisionFor(windowId)
            val output = JSONArray()
            val path = (snapshot?.rootPath ?: emptyList()).toMutableList()
            val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
            var matched = 0
            var visited = 0
            var reads = 0
            var missing = false
            fun visit(node: AccessibilityNodeInfo, depth: Int, parentIndex: Int): Boolean {
                checkActive()
                if (visited >= MAX_CAPTURE_NODES || SystemClock.elapsedRealtime() >= deadline) return false
                val index = visited++
                if (node.isVisibleToUser && selector.matches(node)) {
                    matched++
                    if (output.length() < MAX_CLICK_PREVIEWS) {
                        output.put(node.toCaptureJson(index, parentIndex, path.lastOrNull() ?: -1, path))
                    }
                }
                val count = node.childCount
                if (count != 0 && (depth >= MAX_CAPTURE_DEPTH || path.size >= MAX_NODE_PATH)) {
                    missing = true
                    return true
                }
                for (slot in 0 until count) {
                    checkActive()
                    if (++reads > MAX_CAPTURE_READS || SystemClock.elapsedRealtime() >= deadline) return false
                    val child = node.getChild(slot)
                    if (child == null) {
                        missing = true
                        continue
                    }
                    path.add(slot)
                    try {
                        if (!visit(child, depth + 1, index)) return false
                    } finally {
                        child.recycle()
                        path.removeAt(path.lastIndex)
                    }
                }
                return true
            }
            val complete = withNodePath(root, path, checkActive) { branch -> visit(branch, 0, -1) } && !missing
            checkActive()
            withWindowRoot(windowId, selectedDisplay, foreground = requireForeground) { current, _ ->
                current.requireWindow(root.packageName.toString(), windowId)
                if (display.screenGeometry() != screen || revisionFor(windowId) != revision) {
                    throw ElementRequestException("STALE_WINDOW", "窗口或屏幕方向已变化，请重新采集元素")
                }
            }
            root.treeResult(selectedDisplay, screen, if (complete) output else JSONArray())
                .put("scopeRootPath", JSONArray(snapshot?.rootPath ?: emptyList<Int>()))
                .put("matchedCount", matched.takeIf { complete }).put("truncated", !complete)
        }
    }

    private fun resolveRelated(request: JSONObject, checkActive: () -> Unit, perform: Boolean = false): JSONObject {
        val action = request.requiredString("action", 32)
        val checkTargetReady = request.optionalBoolean("checkTargetReady")
        val previewCandidates = !perform && request.optionalBoolean("previewCandidates")
        val actionId = when (action) {
            "clickElement" -> AccessibilityNodeInfo.ACTION_CLICK
            "setText" -> AccessibilityNodeInfo.ACTION_SET_TEXT
            "waitElement", "swipe" -> null
            else -> throw ElementRequestException("INVALID_ACTION", "不支持该关系定位动作")
        }
        if (perform && actionId == null) throw ElementRequestException("INVALID_ACTION", "手机端只执行关系定位的点击和输入")
        if (checkTargetReady && action == "waitElement") {
            throw ElementRequestException("INVALID_ACTION", "独立等待无需检查动作就绪状态")
        }
        val selector = Selector.parse(request.optJSONObject("selector"))
        val scope = if (request.isNull("scope")) null else Selector.parse(request.optJSONObject("scope"))
        val expected = if (request.isNull("expectedTarget")) null else Selector.parse(request.optJSONObject("expectedTarget"))
        val requestedWindow = request.optionalIndex("windowId")
        val requestedDisplay = request.optionalIndex("displayId")
        val requestedPackage = request.optionalString("packageName")
        if (perform && (expected?.bounds == null || requestedWindow == null || requestedPackage == null)) {
            throw ElementRequestException("INVALID_SELECTOR", "执行前需提供已验证的窗口和目标边界")
        }
        val relations = request.optJSONArray("relations")
            ?: throw ElementRequestException("INVALID_SELECTOR", "关系条件须为数组")
        if (relations.length() > MAX_RELATED_CONDITIONS || relations.length() == 0 && scope == null) {
            throw ElementRequestException("INVALID_SELECTOR", "请提供窗口内范围或最多 $MAX_RELATED_CONDITIONS 条关系条件")
        }
        val conditions = List(relations.length()) { index ->
            val value = relations.optJSONObject(index)
                ?: throw ElementRequestException("INVALID_SELECTOR", "每条关系须为 JSON 对象")
            val kind = value.requiredString("kind", 32)
            if (kind !in RELATED_KINDS) throw ElementRequestException("INVALID_SELECTOR", "不支持该关系类型")
            val depth = value.requiredInteger("depth")
            if (depth !in 1..MAX_RELATION_DEPTH) throw ElementRequestException("INVALID_SELECTOR", "关系深度须在 1 至 $MAX_RELATION_DEPTH 层之间")
            val container = if (value.isNull("container")) null else Selector.parse(value.optJSONObject("container"))
            if (kind in CONTAINER_RELATIONS && container == null && scope == null) {
                throw ElementRequestException("INVALID_SELECTOR", "容器或空间关系须提供容器条件或定位范围")
            }
            if (kind !in CONTAINER_RELATIONS && container != null) {
                throw ElementRequestException("INVALID_SELECTOR", "该关系不接受容器条件")
            }
            RelatedCondition(kind, Selector.parse(value.optJSONObject("selector")), depth, container)
        }
        val arguments = if (perform && action == "setText") request.setTextArguments() else null
        return withWindowRoot(requestedWindow, requestedDisplay, foreground = true) { root, displayId ->
            val packageName = root.packageName.toString()
            val windowId = root.windowId
            if (requestedPackage != null) root.requireWindow(requestedPackage, requestedWindow ?: windowId)
            val display = getSystemService(DisplayManager::class.java)?.getDisplay(displayId)
            val screen = display?.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认所选窗口的屏幕坐标")
            val revision = revisionFor(windowId)
            val screenBounds = Rect(0, 0, screen.width, screen.height)
            val indexedScope = scope?.let { findRelatedScope(root, it, checkActive) }
            val scopePath = indexedScope?.path.orEmpty()
            val lookup = RelatedLookup(selector, scope.takeIf { indexedScope == null }, conditions, action,
                actionId, screenBounds, minOf(MAX_CAPTURE_DEPTH, MAX_NODE_PATH - scopePath.size), previewCandidates, checkActive)
            if (indexedScope == null) {
                lookup.scan(root)
            } else if (indexedScope.count == 1) {
                withNodePath(root, scopePath, checkActive) { selectedScope ->
                    if (!selectedScope.isVisibleToUser || scope?.matches(selectedScope) != true) {
                        throw ElementRequestException("STALE_ELEMENT", "定位范围已变化，请重新验证")
                    }
                    lookup.scan(selectedScope)
                }
            }
            val scopeCount = indexedScope?.count ?: lookup.scopeCount
            val matches = lookup.matches()
            fun confirmWindow() {
                checkActive()
                withWindowRoot(requestedWindow, requestedDisplay, foreground = true) { current, currentDisplay ->
                    current.requireWindow(packageName, windowId)
                    if (currentDisplay != displayId || display.screenGeometry() != screen || revisionFor(windowId) != revision) {
                        throw ElementRequestException("STALE_WINDOW", "窗口或屏幕方向已变化，请重新验证定位")
                    }
                }
            }
            if (perform) {
                if (!lookup.complete) throw ElementRequestException("TREE_LIMIT", "窗口元素未读取完整，无法确认关系定位唯一")
                if (scope != null && scopeCount == 0) throw ElementRequestException("SCOPE_NOT_FOUND", "未找到定位范围")
                if (scope != null && scopeCount > 1) throw ElementRequestException("AMBIGUOUS_SCOPE", "定位范围匹配多个容器")
                if (matches.isEmpty()) throw ElementRequestException("ELEMENT_NOT_FOUND", "当前窗口没有符合全部关系的目标")
                if (matches.size > 1) throw ElementRequestException("AMBIGUOUS_ELEMENT", "关系条件匹配多个目标")
                val index = matches.single()
                val match = lookup.nodes[index]
                if (!match.eligible) throw ElementRequestException("ACTION_UNAVAILABLE", "当前目标不支持该动作")
                val path = scopePath + lookup.path(index)
                withNodePath(root, path, checkActive) { target ->
                    if (!target.refresh() || !target.isVisibleToUser || !target.isEnabled || !selector.matches(target) ||
                        expected?.matches(target) != true || target.bounds() != match.bounds ||
                        target.actionList.none { it.id == actionId }) {
                        throw ElementRequestException("STALE_ELEMENT", "已验证的目标或动作能力已变化")
                    }
                    val visible = target.bounds()
                    if (!visible.intersect(screenBounds)) throw ElementRequestException("STALE_ELEMENT", "目标已移出屏幕")
                    val anchor = lookup.anchorInTarget(index, visible)
                    val point = if (checkTargetReady) {
                        checkReadyTarget(request, root, target, displayId, screen, action, selector, checkActive,
                            path, anchor, performing = true).point
                    } else findRelatedForegroundPoint(root, displayId, screen, path, visible, anchor, checkActive)
                    confirmWindow()
                    requireForegroundPoint(windowId, displayId, point)
                    checkActive()
                    if (arguments != null) {
                        performTextInput(request, target, arguments, packageName, displayId, screen, checkActive)
                    } else {
                        if (!target.performAction(actionId!!)) {
                            throw ElementRequestException("ACTION_REJECTED", "Android 未接受该元素动作")
                        }
                        JSONObject().put("performed", true)
                    }
                }
            } else {
                val output = JSONArray()
                if (!previewCandidates) {
                    for (index in matches.take(MAX_CLICK_PREVIEWS)) {
                        if (!lookup.withinBudget()) break
                        val path = scopePath + lookup.path(index)
                        withNodePath(root, path, checkActive) { node ->
                            if (node.bounds() != lookup.nodes[index].bounds || !node.isVisibleToUser || !selector.matches(node)) {
                                throw ElementRequestException("STALE_ELEMENT", "关系定位目标已变化，请重新验证")
                            }
                            output.put(node.toCaptureJson(index, lookup.nodes[index].parent, path.lastOrNull() ?: -1, path))
                        }
                    }
                }
                lookup.withinBudget()
                val ready = if (checkTargetReady && lookup.complete && matches.size == 1 &&
                    lookup.nodes[matches.single()].eligible && (scope == null || scopeCount == 1)) {
                    val index = matches.single()
                    val path = scopePath + lookup.path(index)
                    withNodePath(root, path, checkActive) { node ->
                        val bounds = node.bounds()
                        if (bounds != lookup.nodes[index].bounds) {
                            throw ElementRequestException("STALE_ELEMENT", "关系定位目标的位置已改变")
                        }
                        checkReadyTarget(request, root, node, displayId, screen, action, selector, checkActive,
                            path, lookup.anchorInTarget(index, bounds))
                    }
                } else null
                confirmWindow()
                val result = root.treeResult(displayId, screen, if (lookup.complete) output else JSONArray())
                    .put("truncated", !lookup.complete)
                    .put("matchedCount", matches.size.takeIf { lookup.complete })
                    .put("eligibleCount", matches.count { lookup.nodes[it].eligible }.takeIf { lookup.complete })
                    .put("scopeMatchCount", scopeCount.takeIf { lookup.complete && scope != null })
                    .put("readyTargetKey", ready?.key)
                if (previewCandidates) {
                    val candidates = if (lookup.complete) matches.map { index ->
                        val node = lookup.nodes[index]
                        LocatorCandidate(index, node.parent, scopePath + lookup.path(index), checkNotNull(node.locatorIdentity))
                    } else emptyList()
                    startLocatorPreview(root, displayId, screen, revision, result, candidates, checkActive)
                } else result
            }
        }
    }

    private data class RelatedScope(val count: Int, val path: List<Int>? = null)

    private fun findRelatedScope(root: AccessibilityNodeInfo, scope: Selector, checkActive: () -> Unit): RelatedScope? {
        val resourceId = scope.resourceId?.takeIf { ":id/" in it } ?: return null
        val candidates = root.findAccessibilityNodeInfosByViewId(resourceId)
        try {
            if (candidates.size > MAX_CAPTURE_NODES) return null
            var selected = root.takeIf { it.isVisibleToUser && scope.matches(it) }
            var matches = if (selected == null) 0 else 1
            for (node in candidates) {
                checkActive()
                if (node == root || node.windowId != root.windowId || !node.isVisibleToUser || !scope.matches(node)) continue
                if (++matches == 1) selected = node
            }
            // 系统资源查找不一定覆盖嵌入式树，无结果或无法确认真实路径时回退到有界整窗读取。
            if (matches == 0) return null
            if (matches > 1) return RelatedScope(matches)
            val path = pathFromRelatedScope(root, selected!!, checkActive) ?: return null
            return RelatedScope(1, path)
        } finally {
            candidates.forEach { if (it !== root) it.recycle() }
        }
    }

    private fun pathFromRelatedScope(
        root: AccessibilityNodeInfo, scope: AccessibilityNodeInfo, checkActive: () -> Unit,
    ): List<Int>? {
        val path = ArrayList<Int>()
        val deadline = SystemClock.elapsedRealtime() + CAPTURE_PAGE_MS * 3
        var current = scope
        var reads = 0
        try {
            while (current != root) {
                checkActive()
                if (path.size >= MAX_NODE_PATH || SystemClock.elapsedRealtime() >= deadline) return null
                val parent = current.parent ?: return null
                var nextSlot = -1
                var keepParent = false
                try {
                    for (slot in 0 until parent.childCount) {
                        checkActive()
                        if (++reads > MAX_CAPTURE_READS || SystemClock.elapsedRealtime() >= deadline) return null
                        val child = parent.getChild(slot) ?: continue
                        try {
                            if (child == current) {
                                if (nextSlot >= 0) return null
                                nextSlot = slot
                            }
                        } finally {
                            child.recycle()
                        }
                    }
                    if (nextSlot < 0) return null
                    path.add(nextSlot)
                    keepParent = true
                } finally {
                    if (!keepParent) parent.recycle()
                }
                if (current !== scope && current !== root) current.recycle()
                current = parent
            }
            path.reverse()
            return path
        } finally {
            if (current !== scope && current !== root) current.recycle()
        }
    }

    private data class RelatedCondition(val kind: String, val anchor: Selector, val depth: Int, val container: Selector?)

    private class RelatedNode(
        val parent: Int, val slot: Int, val depth: Int, val bounds: Rect?, val target: Boolean,
        val eligible: Boolean, val anchors: Int, val containers: Int, val previousSibling: Int,
        val locatorIdentity: LocatorIdentity?,
    ) {
        var end = 0
        var firstChild = -1
        var lastChild = -1
        var nextSibling = -1
    }

    private inner class RelatedLookup(
        private val selector: Selector, private val scope: Selector?, private val conditions: List<RelatedCondition>,
        private val action: String, private val actionId: Int?, private val screen: Rect,
        private val maxDepth: Int, private val previewCandidates: Boolean, private val checkActive: () -> Unit,
    ) {
        private val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
        private val anchorIndices = List(conditions.size) { ArrayList<Int>() }
        private var reads = 0
        private var comparisons = 0
        private var scopeIndex = 0
        var scopeCount = 0
            private set
        var complete = true
            private set
        val nodes = ArrayList<RelatedNode>()

        fun withinBudget(): Boolean {
            checkActive()
            if (SystemClock.elapsedRealtime() >= deadline) complete = false
            return complete
        }

        fun scan(root: AccessibilityNodeInfo) {
            // 仅保存结构、边界和条件位掩码，按层回收 Android 节点。
            visit(root, -1, -1, 0)
        }

        private fun visit(node: AccessibilityNodeInfo, parent: Int, slot: Int, depth: Int): Boolean {
            checkActive()
            if (nodes.size >= MAX_CAPTURE_NODES || SystemClock.elapsedRealtime() >= deadline) {
                complete = false
                return false
            }
            val index = nodes.size
            val visible = node.isVisibleToUser
            val bounds = if (visible) node.bounds().takeIf { !it.isEmpty && Rect.intersects(it, screen) } else null
            val selected = bounds != null && selector.matches(node)
            val eligible = selected && node.isEnabled && when {
                actionId != null -> node.actionList.any { it.id == actionId }
                action == "swipe" -> node.isScrollable
                else -> true
            }
            var anchors = 0
            var containers = 0
            if (visible) {
                if (scope?.matches(node) == true) {
                    scopeCount++
                    scopeIndex = index
                }
                conditions.forEachIndexed { conditionIndex, condition ->
                    if (condition.anchor.matches(node)) {
                        anchors = anchors or (1 shl conditionIndex)
                        anchorIndices[conditionIndex].add(index)
                    }
                    if (condition.container?.matches(node) == true) containers = containers or (1 shl conditionIndex)
                }
            }
            val parentNode = nodes.getOrNull(parent)
            val entry = RelatedNode(parent, slot, depth, bounds, selected, eligible, anchors, containers,
                parentNode?.lastChild ?: -1, if (selected && previewCandidates) node.locatorIdentity(checkNotNull(bounds)) else null)
            if (parentNode != null) {
                if (entry.previousSibling >= 0) nodes[entry.previousSibling].nextSibling = index else parentNode.firstChild = index
                parentNode.lastChild = index
            }
            nodes.add(entry)
            val count = node.childCount
            if (depth >= maxDepth && count > 0) {
                complete = false
            } else {
                for (childSlot in 0 until count) {
                    checkActive()
                    if (++reads > MAX_CAPTURE_READS || SystemClock.elapsedRealtime() >= deadline) {
                        complete = false
                        return false
                    }
                    val child = node.getChild(childSlot)
                    if (child == null) {
                        complete = false
                        continue
                    }
                    try {
                        if (!visit(child, index, childSlot, depth + 1)) return false
                    } finally {
                        child.recycle()
                    }
                }
            }
            entry.end = nodes.size
            return true
        }

        fun matches(): List<Int> {
            if (!complete || nodes.isEmpty() || scope != null && scopeCount != 1) return emptyList()
            val result = ArrayList<Int>()
            for (index in scopeIndex until nodes[scopeIndex].end) {
                if (!withinBudget()) return emptyList()
                if (nodes[index].target && conditions.indices.all { related(index, it) }) result.add(index)
            }
            return result
        }

        private fun isAnchor(index: Int, conditionIndex: Int): Boolean =
            index >= scopeIndex && index < nodes[scopeIndex].end && nodes[index].anchors and (1 shl conditionIndex) != 0

        private fun related(index: Int, conditionIndex: Int): Boolean {
            val node = nodes[index]
            val condition = conditions[conditionIndex]
            if (anchorIndices[conditionIndex].isEmpty()) return false
            return when (condition.kind) {
                "parent" -> isAnchor(node.parent, conditionIndex)
                "ancestor" -> {
                    var parent = node.parent
                    repeat(condition.depth) {
                        if (parent < scopeIndex) return false
                        if (isAnchor(parent, conditionIndex)) return true
                        parent = nodes[parent].parent
                    }
                    false
                }
                "child" -> anySibling(node.firstChild, conditionIndex)
                "descendant" -> anyRelatedDescendant(index, conditionIndex, condition.depth)
                "sibling" -> node.parent >= scopeIndex && anySibling(nodes[node.parent].firstChild, conditionIndex, index)
                "previousSibling" -> isAnchor(node.previousSibling, conditionIndex) && nodes[node.previousSibling].slot == node.slot - 1
                "nextSibling" -> isAnchor(node.nextSibling, conditionIndex) && nodes[node.nextSibling].slot == node.slot + 1
                else -> {
                    var parent = node.parent
                    repeat(condition.depth) {
                        if (parent < scopeIndex) return false
                        val inContainer = if (condition.container == null) parent == scopeIndex
                            else nodes[parent].containers and (1 shl conditionIndex) != 0
                        if (inContainer && anyRelatedDescendant(parent, conditionIndex, condition.depth, index, condition.kind)) return true
                        if (!complete) return false
                        parent = nodes[parent].parent
                    }
                    false
                }
            }
        }

        private fun anySibling(first: Int, conditionIndex: Int, excluded: Int = -1): Boolean {
            var next = first
            while (next >= 0) {
                if (!comparisonAllowed()) return false
                if (next != excluded && isAnchor(next, conditionIndex)) return true
                next = nodes[next].nextSibling
            }
            return false
        }

        private fun anyRelatedDescendant(
            ancestor: Int, conditionIndex: Int, depth: Int, target: Int = -1, kind: String = "descendant",
        ): Boolean {
            val end = nodes[ancestor].end
            val maxDepth = nodes[ancestor].depth + depth
            val anchors = anchorIndices[conditionIndex]
            val start = anchors.binarySearch(ancestor + 1).let { if (it < 0) -it - 1 else it }
            for (offset in start until anchors.size) {
                if (!comparisonAllowed()) return false
                val index = anchors[offset]
                if (index >= end) return false
                if (index == target || nodes[index].depth > maxDepth) continue
                if (kind == "above" || kind == "below") {
                    val anchor = nodes[index].bounds ?: continue
                    val bounds = nodes[target].bounds ?: return false
                    if (anchor.left >= bounds.right || bounds.left >= anchor.right) continue
                    if (kind == "above" && anchor.bottom > bounds.top || kind == "below" && anchor.top < bounds.bottom) continue
                }
                return true
            }
            return false
        }

        private fun comparisonAllowed(): Boolean {
            if (++comparisons > MAX_RELATION_COMPARISONS) complete = false
            return complete && (comparisons % 64 != 0 || withinBudget())
        }

        fun path(index: Int): List<Int> {
            val path = ArrayList<Int>()
            var current = index
            while (nodes[current].parent >= 0) {
                path.add(nodes[current].slot)
                current = nodes[current].parent
            }
            path.reverse()
            return path
        }

        fun anchorInTarget(index: Int, visible: Rect): Rect? {
            val target = nodes[index]
            for ((conditionIndex, condition) in conditions.withIndex()) {
                if (condition.kind != "child" && condition.kind != "descendant") continue
                val anchors = anchorIndices[conditionIndex]
                val first = anchors.binarySearch(index + 1).let { if (it < 0) -it - 1 else it }
                for (offset in first until anchors.size) {
                    val anchorIndex = anchors[offset]
                    if (anchorIndex >= target.end) break
                    checkActive()
                    val anchor = nodes[anchorIndex]
                    if (condition.kind == "child" && anchor.parent != index || anchor.depth > target.depth + condition.depth)
                        continue
                    val overlap = anchor.bounds?.let(::Rect) ?: continue
                    if (overlap.intersect(visible)) return overlap
                }
            }
            return null
        }
    }

    private inline fun <T> withListedWindows(action: (List<Pair<Int, List<AccessibilityWindowInfo>>>) -> T): T {
        val result = if (Build.VERSION.SDK_INT >= 30) {
            val all = windowsOnAllDisplays
            List(all.size()) { all.keyAt(it) to all.valueAt(it) }
        } else {
            listOf(Display.DEFAULT_DISPLAY to windows)
        }
        return try {
            action(result)
        } finally {
            result.forEach { (_, entries) -> entries.forEach(AccessibilityWindowInfo::recycle) }
        }
    }

    private inline fun <T> withWindowRoot(
        windowId: Int?, displayId: Int?, foreground: Boolean = false, action: (AccessibilityNodeInfo, Int) -> T,
    ): T {
        if (windowId == null && displayId == null) return withActiveRoot { root ->
            val selectedDisplay = if (Build.VERSION.SDK_INT >= 30) {
                getSystemService(DisplayManager::class.java)?.let { root.displayId(it) }
                    ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认活动窗口所在的屏幕")
            } else Display.DEFAULT_DISPLAY
            action(root, selectedDisplay)
        }
        return withListedWindows { displays ->
            val candidate = displays.asSequence().filter { displayId == null || it.first == displayId }
                .flatMap { (display, entries) ->
                    entries.asSequence().filter { window ->
                        if (windowId == null) window.isActive else window.id == windowId
                    }.map { display to it }
                }.firstOrNull() ?: throw ElementRequestException("WINDOW_UNAVAILABLE", "所选窗口已关闭或无法读取")
            val (selectedDisplay, window) = candidate
            if (foreground && !window.isActive) {
                throw ElementRequestException("WINDOW_NOT_FOREGROUND", "请先在手机上将所选窗口切换到前台")
            }
            val root = window.root
                ?: throw ElementRequestException("WINDOW_UNAVAILABLE", "所选窗口没有可读取的元素根节点")
            try {
                if (root.packageName.isNullOrBlank() || root.windowId != window.id) {
                    throw ElementRequestException("WINDOW_UNAVAILABLE", "无法确认所选窗口的元素根节点")
                }
                action(root, selectedDisplay)
            } finally {
                root.recycle()
            }
        }
    }

    private inline fun <T> withNodePath(
        root: AccessibilityNodeInfo, path: List<Int>, checkActive: () -> Unit, action: (AccessibilityNodeInfo) -> T,
    ): T {
        var current = root
        try {
            for (slot in path) {
                checkActive()
                val next = current.getChild(slot)
                    ?: throw ElementRequestException("NODE_UNAVAILABLE", "所选子树路径已无法读取，请重新采集元素")
                if (current !== root) current.recycle()
                current = next
            }
            return action(current)
        } finally {
            if (current !== root) current.recycle()
        }
    }

    private fun getElementsAtPoint(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val x = request.requiredFraction("x")
        val y = request.requiredFraction("y")
        val workflow = request.optionalBoolean("workflow")
        val includeRelated = request.optionalBoolean("includeRelatedCandidates") && workflow
        val windowId = request.optionalIndex("windowId")
        val requestedDisplay = request.optionalIndex("displayId")
        return withWindowRoot(windowId, requestedDisplay, foreground = true) { root, displayId ->
            val displays = getSystemService(DisplayManager::class.java)
            val display = displays?.getDisplay(displayId)
            val screen = display?.screenGeometry() ?: throw ElementRequestException(
                "SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标",
            )
            val point = Point((x * screen.width).toInt().coerceAtMost(screen.width - 1),
                (y * screen.height).toInt().coerceAtMost(screen.height - 1))
            requireForegroundPoint(root.windowId, displayId, point)
            val nodes = JSONArray()
            val hits = JSONArray()
            val relatedHits = if (includeRelated) JSONArray() else null
            val result = root.treeResult(displayId, screen, nodes)
                .put("hitNodeIndices", hits)
                .put("hitSearchComplete", true)
            val anchors = JSONArray()
            if (workflow) result.put("workflowAnchorTexts", anchors).put("supportsWorkflowCandidateResolution", true)
            val (complete, omitted, relatedOmitted) = PointSearch(point, screen, nodes, hits,
                MAX_TREE_BYTES - result.utf8Size(), checkActive, workflow, relatedHits).use { search ->
                val visited = search.visit(root, root.bounds())
                if (workflow && visited) search.collectAnchors(anchors)
                Triple(visited, search.omitted, search.relatedOmitted)
            }

            checkActive()
            withWindowRoot(windowId, requestedDisplay, foreground = true) { current, currentDisplayId ->
                current.requireWindow(root.packageName.toString(), root.windowId)
                if (currentDisplayId != displayId || display.screenGeometry() != screen) {
                    throw ElementRequestException("STALE_WINDOW", "窗口所在屏幕或方向已变化，请重新检查")
                }
                requireForegroundPoint(root.windowId, displayId, point)
            }
            if (!complete) {
                // 超过预算后不能排除未读取的前景，避免将背景当成命中结果。
                result.put("nodes", JSONArray()).put("hitNodeIndices", JSONArray())
            }
            if (relatedHits != null) {
                val combined = JSONArray()
                if (complete) {
                    for (index in 0 until hits.length()) combined.put(hits.getInt(index))
                    for (index in 0 until relatedHits.length()) combined.put(relatedHits.getInt(index))
                }
                result.put("hitNodeIndices", combined).put("workflowFrontHitIndices", if (complete) hits else JSONArray())
                    .put("relatedCandidatesTruncated", relatedOmitted)
            }
            result.put("hitSearchComplete", complete).put("truncated", !complete || omitted)
        }
    }

    private data class ReadyTarget(val path: List<Int>, val key: String, val point: Point)

    private fun checkReadyTarget(
        request: JSONObject, root: AccessibilityNodeInfo, target: AccessibilityNodeInfo, displayId: Int,
        screen: ScreenGeometry, action: String, selector: Selector?, checkActive: () -> Unit,
        knownPath: List<Int>? = null, anchor: Rect? = null, performing: Boolean = false,
    ): ReadyTarget {
        val path = knownPath ?: pathFromRelatedScope(root, target, checkActive)
            ?: throw ElementRequestException("TARGET_NOT_READY", "暂时无法确认目标所在的树路径")
        val bounds = target.bounds()
        val visible = Rect(bounds)
        if (!visible.intersect(Rect(0, 0, screen.width, screen.height))) {
            throw ElementRequestException("TARGET_NOT_READY", "目标已经移出屏幕")
        }
        val key = target.readyTargetKey(displayId, screen)
        if (performing && (request.isNull("expectedPath") ||
                request.requiredString("expectedReadyTargetKey", 1024) != key ||
                request.optionalPath("expectedPath") != path)) {
            throw ElementRequestException("TARGET_NOT_READY", "目标节点、路径或屏幕状态已变化")
        }
        val track = if (request.isNull("swipeTrack")) null else request.optJSONObject("swipeTrack")
            ?: throw ElementRequestException("BAD_REQUEST", "滑动轨迹必须为 JSON 对象")
        val point = if (track == null) {
            val clippedAnchor = anchor?.let { Rect(it).takeIf { candidate -> candidate.intersect(visible) } }
            findRelatedForegroundPoint(root, displayId, screen, path, visible, clippedAnchor, checkActive, action == "swipe")
        } else {
            if (action != "swipe" || displayId != Display.DEFAULT_DISPLAY) {
                throw ElementRequestException("INVALID_ACTION", "只能校验主屏幕上的容器滑动轨迹")
            }
            val start = Point(track.requiredInteger("x"), track.requiredInteger("y"))
            val end = Point(track.requiredInteger("toX"), track.requiredInteger("toY"))
            if (!visible.contains(start.x, start.y) || !visible.contains(end.x, end.y) || start == end) {
                throw ElementRequestException("TARGET_NOT_READY", "滑动轨迹已超出当前容器范围")
            }
            val middle = Point(start.x + (end.x - start.x) / 2, start.y + (end.y - start.y) / 2)
            val deadline = SystemClock.elapsedRealtime() + POINT_SEARCH_MS
            val rootBounds = root.bounds()
            for (sample in listOf(start, middle, end).distinct()) {
                if (!hasForegroundTarget(root, rootBounds, screen, sample, path, checkActive, deadline, path)) {
                    throw ElementRequestException("ELEMENT_NOT_FOREGROUND", "滑动轨迹不在容器的前景分支内")
                }
                requireForegroundPoint(root.windowId, displayId, sample)
            }
            start
        }
        if (!target.refresh() || !target.isVisibleToUser || !target.isEnabled || target.bounds() != bounds ||
            target.readyTargetKey(displayId, screen) != key || selector?.matches(target) == false ||
            (if (action == "clickElement") !target.supportsClick() else !target.supportsResolvedAction(action)) ||
            !withNodePath(root, path, checkActive) { it == target }) {
            throw ElementRequestException("TARGET_NOT_READY", "目标节点在前景核验时已变化")
        }
        requireForegroundPoint(root.windowId, displayId, point)
        return ReadyTarget(path, key, point)
    }

    // Android 节点哈希由来源节点及窗口身份生成，不取易变文本或全页面修订号。
    private fun AccessibilityNodeInfo.readyTargetKey(displayId: Int, screen: ScreenGeometry): String =
        "${hashCode()}:$displayId:${screen.width}:${screen.height}:${screen.rotation}:${captureUniqueId().orEmpty()}"

    private fun findRelatedForegroundPoint(
        root: AccessibilityNodeInfo, displayId: Int, screen: ScreenGeometry, path: List<Int>, visible: Rect,
        anchor: Rect?, checkActive: () -> Unit, allowScrollContainer: Boolean = false,
    ): Point {
        val centerX = visible.centerX()
        val centerY = visible.centerY()
        val insetX = visible.width() / 5
        val insetY = visible.height() / 5
        val points = listOfNotNull(Point(centerX, centerY), anchor?.let { Point(it.centerX(), it.centerY()) },
            Point(visible.left + insetX, centerY), Point(visible.right - 1 - insetX, centerY),
            Point(centerX, visible.top + insetY), Point(centerX, visible.bottom - 1 - insetY)).distinct()
        val deadline = SystemClock.elapsedRealtime() + POINT_SEARCH_MS
        val rootBounds = root.bounds()
        var windowCovered = false
        // 全宽列表行的中心可能是语义留白，只在同一目标分支内核验其他位置。
        for (point in points) {
            val matches = hasForegroundTarget(root, rootBounds, screen, point, path, checkActive, deadline,
                path.takeIf { allowScrollContainer })
            if (matches) {
                if (!windowCoversPoint(root.windowId, displayId, point)) return point
                windowCovered = true
            }
        }
        if (windowCovered) throw ElementRequestException("WINDOW_NOT_FOREGROUND", "目标的前景区域已被更上层的窗口覆盖")
        throw ElementRequestException("ELEMENT_NOT_FOREGROUND", "无法确认目标有可操作的前景区域，请检查是否被遮挡")
    }

    private fun hasForegroundTarget(
        root: AccessibilityNodeInfo, rootBounds: Rect, screen: ScreenGeometry, point: Point,
        path: List<Int>, checkActive: () -> Unit, deadline: Long, scrollPath: List<Int>?,
    ): Boolean = PointSearch(point, screen, JSONArray(), JSONArray(), 0, checkActive, true,
        emitHits = false, deadline = deadline, scrollPath = scrollPath).use { search ->
        if (!search.visit(root, rootBounds)) {
            throw ElementRequestException("TREE_LIMIT", "无法确认目标所在的前景分支")
        }
        search.containsFrontPath(path)
    }

    private fun requireForegroundPoint(windowId: Int, displayId: Int, point: Point) {
        if (windowCoversPoint(windowId, displayId, point))
            throw ElementRequestException("WINDOW_NOT_FOREGROUND", "该位置已被更上层的窗口覆盖")
    }

    private fun windowCoversPoint(windowId: Int, displayId: Int, point: Point): Boolean = withListedWindows { displays ->
        val entries = displays.firstOrNull { it.first == displayId }?.second ?: return@withListedWindows false
        val selected = entries.firstOrNull { it.id == windowId } ?: return@withListedWindows false
        entries.any { window -> window.layer > selected.layer && window.covers(point) }
    }

    private fun AccessibilityWindowInfo.covers(point: Point): Boolean =
        if (Build.VERSION.SDK_INT >= 30) Region().also(::getRegionInScreen).contains(point.x, point.y)
        else Rect().also(::getBoundsInScreen).contains(point.x, point.y)

    private fun AccessibilityNodeInfo.treeResult(displayId: Int?, screen: ScreenGeometry?, nodes: JSONArray) = JSONObject()
        .put("packageName", packageName.toString())
        .put("windowId", windowId)
        .put("truncated", false)
        .put("nodes", nodes)
        .put("displayId", displayId)
        .put("screenWidth", screen?.width)
        .put("screenHeight", screen?.height)
        .put("rotation", screen?.rotation)
        .put("capturedAtUnixMs", System.currentTimeMillis())
        .put("revision", revisionFor(windowId))
        .put("supportsPointQuery", true)
        .put("supportsClickResolution", true)
        .put("supportsInputLabel", true)

    private inner class PointSearch(
        private val point: Point,
        private val screen: ScreenGeometry,
        private val nodes: JSONArray,
        private val hits: JSONArray,
        private var remainingBytes: Int,
        private val checkActive: () -> Unit,
        private val frontBranchOnly: Boolean,
        private val relatedHits: JSONArray? = null,
        private val emitHits: Boolean = true,
        private val deadline: Long = SystemClock.elapsedRealtime() + POINT_SEARCH_MS,
        private val scrollPath: List<Int>? = null,
    ) : AutoCloseable {
        private val path = ArrayList<PointPathNode>()
        private var reads = 1
        private var nextIndex = 0
        private var frontBranchFound = false
        private var frontIndices = emptySet<Int>()
        private var frontSlots: List<Int>? = null
        private var relatedBytes = MAX_RELATED_POINT_BYTES
        private var anchorScope: PointAnchorScope? = null
        var omitted = false
            private set
        var relatedOmitted = false
            private set

        fun containsFrontPath(target: List<Int>): Boolean =
            frontSlots?.let { target.size <= it.size && target.indices.all { index -> target[index] == it[index] } } == true

        fun visit(node: AccessibilityNodeInfo, bounds: Rect, slot: Int = -1): Boolean {
            if (!bounds.canReach(point) || frontBranchOnly && path.isNotEmpty() && !bounds.isEmpty && !node.isVisibleToUser) return true
            if (!withinBudget() || path.size >= MAX_POINT_DEPTH) return false
            val current = PointPathNode(node, bounds, nextIndex++, path.lastOrNull()?.index ?: -1, slot)
            path.add(current)
            val children = ArrayList<PointBranch>()
            try {
                for (position in node.childCount - 1 downTo 0) {
                    if (reads >= MAX_POINT_READS || !withinBudget()) return false
                    reads++
                    val child = node.getChild(position) ?: continue
                    val childBounds = child.bounds()
                    // 空尺寸语义父节点可继续检查，已知视口外的分支即使声称可见也不应被推荐。
                    if (!childBounds.canReach(point) || childBounds.isEmpty && child.childCount == 0) {
                        child.recycle()
                    } else {
                        children.add(PointBranch(child, childBounds, position))
                    }
                }
                children.sortWith(compareByDescending<PointBranch> { !frontBranchOnly && it.bounds.contains(point.x, point.y) }
                    .thenByDescending { it.node.drawingOrder }.thenByDescending { it.position })
                for (child in children) {
                    if (!visit(child.node, child.bounds, child.position)) {
                        if (relatedHits == null || !frontBranchFound) return false
                        relatedOmitted = true
                        break
                    }
                    // 额外关系候选由用户显式选择，自动操作仍只看第一条前景分支。
                    if (frontBranchOnly && frontBranchFound && (relatedHits == null || relatedOmitted)) break
                }
                if (!withinBudget()) {
                    if (relatedHits == null || !frontBranchFound) return false
                    relatedOmitted = true
                }
                val scrollContainer = scrollPath != null && node.isVisibleToUser && node.isEnabled && node.isScrollable &&
                    scrollPath.size == path.lastIndex && scrollPath.indices.all { scrollPath[it] == path[it + 1].slot }
                if ((current.parentIndex >= 0 || scrollContainer) && bounds.contains(point.x, point.y)) {
                    val candidate = node.isPointCandidate(bounds, screen)
                    // 前景叶节点缺少语义时仍挡住后面的分支，可继续在同一条祖先链查找。
                    if (frontBranchOnly && !frontBranchFound &&
                        (candidate || scrollContainer || node.isImportantForAccessibility && node.isVisibleToUser &&
                            node.childCount == 0 && !node.className.isNullOrBlank())) {
                        frontBranchFound = true
                        if (relatedHits != null) frontIndices = path.mapTo(HashSet()) { it.index }
                        if (emitHits) rememberAnchorScope(current) else frontSlots = path.drop(1).map { it.slot }
                    }
                    if (candidate && emitHits) addHit(current.index)
                }
                return true
            } finally {
                children.forEach { it.node.recycle() }
                path.removeAt(path.lastIndex)
            }
        }

        private fun withinBudget(): Boolean {
            checkActive()
            return SystemClock.elapsedRealtime() < deadline
        }

        private fun addHit(index: Int) {
            val related = relatedHits != null && index !in frontIndices
            val destination = if (related) relatedHits else hits
            if ((if (related) relatedOmitted else omitted) || destination.length() >= MAX_POINT_HITS) {
                if (related) relatedOmitted = true else omitted = true
                return
            }
            val missing = path.filterNot { it.included }
            val slots = path.drop(1).map { it.slot }
            val entries = path.mapIndexedNotNull { depth, item ->
                if (item.included) null else item.node.toCaptureJson(item.index, item.parentIndex, item.slot, slots.subList(0, depth))
            }
            val bytes = entries.sumOf { it.utf8Size() + 1 } + index.toString().length + 1
            if (bytes > remainingBytes || related && bytes > relatedBytes) {
                if (related) relatedOmitted = true else omitted = true
                return
            }
            remainingBytes -= bytes
            if (related) relatedBytes -= bytes
            entries.forEach { nodes.put(it) }
            missing.forEach { it.included = true }
            destination.put(index)
        }

        private fun rememberAnchorScope(target: PointPathNode) {
            val listIndex = path.indexOfLast { it.node.isScrollable || it.node.collectionInfo != null }
            val localPath = path.subList(listIndex + 1, path.size)
            val row = localPath.lastOrNull { it.node.collectionItemInfo != null && !it.node.isScrollable }
                ?: localPath.firstOrNull()?.takeIf { listIndex >= 0 && it != target && it.bounds.isRow() }
                ?: localPath.asReversed().firstOrNull { it != target && it.node.childCount > 1 && it.bounds.isRow() }
                ?: return
            if (!row.bounds.contains(point.x, point.y)) return
            anchorScope = PointAnchorScope(AccessibilityNodeInfo.obtain(row.node), AccessibilityNodeInfo.obtain(target.node), target.bounds)
        }

        private fun Rect.isRow(): Boolean {
            val height = bottom.toLong() - top
            return height in 1..(screen.height / 3).toLong() && right.toLong() - left >= 2 * height
        }

        fun collectAnchors(result: JSONArray) {
            val scope = anchorScope ?: return
            if (hits.length() == 0) return
            val priorities = LinkedHashMap<String, Int>()
            visitNodes(scope.row, MAX_WORKFLOW_ANCHOR_NODES, MAX_DEPTH, ::withinBudget) { node, _, _ ->
                if (node != scope.target && node.isVisibleToUser && node.isEnabled && !node.isEditable &&
                    !node.isPassword && (Build.VERSION.SDK_INT < 34 || !node.isAccessibilityDataSensitive) &&
                    node.bounds().let { !it.isEmpty && it.top < scope.bounds.bottom && scope.bounds.top < it.bottom }) {
                    val label = (node.text.optionalText() ?: node.contentDescription.optionalText())
                        ?.takeIf { it.isNotBlank() && it == it.trim() && !scope.target.matchesAnchor(it) }
                    if (label != null) {
                        val priority = when {
                            Build.VERSION.SDK_INT >= 28 && node.isHeading -> 0
                            !node.isClickable -> 1
                            else -> 2
                        }
                        priorities[label] = minOf(priorities[label] ?: priority, priority)
                    }
                }
                true
            }
            for ((label, _) in priorities.entries.sortedBy { it.value }.take(MAX_WORKFLOW_ANCHORS)) {
                val bytes = JSONObject.quote(label).toByteArray(Charsets.UTF_8).size + 1
                if (bytes > remainingBytes) break
                remainingBytes -= bytes
                result.put(label)
            }
        }

        override fun close() {
            anchorScope?.row?.recycle()
            anchorScope?.target?.recycle()
        }
    }

    private class PointPathNode(
        val node: AccessibilityNodeInfo, val bounds: Rect, val index: Int, val parentIndex: Int, val slot: Int,
    ) {
        var included = false
    }

    private data class PointBranch(val node: AccessibilityNodeInfo, val bounds: Rect, val position: Int)

    private data class PointAnchorScope(val row: AccessibilityNodeInfo, val target: AccessibilityNodeInfo, val bounds: Rect)

    private fun AccessibilityNodeInfo.isPointCandidate(bounds: Rect, screen: ScreenGeometry): Boolean {
        if (!isVisibleToUser || !isImportantForAccessibility) return false
        val hasLabel = !isPassword && (!text.isNullOrBlank() || !contentDescription.isNullOrBlank())
        val input = isEditable || isCheckable
        val wide = (bounds.right.toLong() - bounds.left) * 10 >= screen.width.toLong() * 9
        val tall = bounds.bottom.toLong() - bounds.top >= screen.height / 2
        if (!hasLabel && !input && wide && (childCount > 0 || isScrollable || tall)) {
            return false
        }
        return hasLabel || input || isClickable || isLongClickable || !viewIdResourceName.isNullOrBlank()
    }

    private fun Rect.canReach(point: Point) = left <= right && top <= bottom && (isEmpty || contains(point.x, point.y))

    private fun JSONObject.utf8Size() = toString().toByteArray(Charsets.UTF_8).size

    private fun AccessibilityNodeInfo.hasCaptureSemantics(): Boolean =
        !text.isNullOrBlank() || !contentDescription.isNullOrBlank() || !viewIdResourceName.isNullOrBlank() ||
            hasProtectedText() || isClickable || isLongClickable || isEditable || isScrollable || isFocusable ||
            isCheckable || supportsSetText()

    private fun AccessibilityNodeInfo.toCaptureJson(
        index: Int, parentIndex: Int, childSlot: Int, path: List<Int>,
    ) = toJson(index, parentIndex)
        .put("childSlot", childSlot).put("path", JSONArray(path))
        .put("layoutOnly", !isImportantForAccessibility || !hasCaptureSemantics())

    private fun AccessibilityNodeInfo.toJson(index: Int, parentIndex: Int): JSONObject {
        val password = isPassword
        val protectedText = hasProtectedText()
        val checked = when {
            !isCheckable -> null
            Build.VERSION.SDK_INT >= 36 -> when (getChecked()) {
                AccessibilityNodeInfo.CHECKED_STATE_FALSE -> false
                AccessibilityNodeInfo.CHECKED_STATE_TRUE -> true
                else -> null
            }
            else -> isChecked
        }
        val availableActions = actionList
        val setText = availableActions.firstOrNull { it.id == AccessibilityNodeInfo.ACTION_SET_TEXT }
        val limitedActions = availableActions.take(MAX_NODE_ACTIONS)
        val actions = JSONArray()
        // 输入能力仍要在动作列表达到上限时传给桌面端。
        for (action in if (setText != null && setText !in limitedActions) limitedActions.dropLast(1) + setText else limitedActions) {
            val label = if (protectedText) null else action.label.optionalText(MAX_ACTION_LABEL_LENGTH)
            actions.put(JSONObject().put("id", action.id).put("label", label ?: JSONObject.NULL))
        }
        val range = rangeInfo.takeUnless { protectedText }
        val collection = collectionInfo
        val item = collectionItemInfo
        return JSONObject()
            .put("index", index)
            .put("parentIndex", parentIndex)
            .put("childCount", childCount)
            .put("sensitive", protectedText)
            .put("resourceId", viewIdResourceName.stringValue())
            .put("text", if (protectedText) "" else text.stringValue())
            .put("contentDescription", if (protectedText) "" else contentDescription.stringValue())
            .put("className", className.stringValue())
            .put("bounds", bounds().toJson())
            .put("clickable", isClickable)
            .put("editable", isEditable)
            .put("longClickable", isLongClickable)
            .put("scrollable", isScrollable)
            .put("enabled", isEnabled)
            .put("visibleToUser", isVisibleToUser)
            .put("focusable", isFocusable)
            .put("focused", isFocused)
            .put("accessibilityFocused", isAccessibilityFocused)
            .put("selected", isSelected)
            .put("checkable", isCheckable)
            .put("checked", checked)
            .put("password", password)
            .put("inputType", inputType.takeIf { it != 0 })
            .put("maxTextLength", maxTextLength.takeIf { it >= 0 })
            .put("drawingOrder", drawingOrder.takeIf { it > 0 })
            .put("heading", if (Build.VERSION.SDK_INT >= 28) isHeading else null)
            .put("rangeMin", range?.min?.takeIf { it.isFinite() })
            .put("rangeMax", range?.max?.takeIf { it.isFinite() })
            .put("rangeCurrent", range?.current?.takeIf { it.isFinite() })
            .put("collectionRowCount", collection?.rowCount?.takeIf { it >= 0 })
            .put("collectionColumnCount", collection?.columnCount?.takeIf { it >= 0 })
            .put("rowIndex", item?.rowIndex?.takeIf { it >= 0 })
            .put("columnIndex", item?.columnIndex?.takeIf { it >= 0 })
            .put("rowSpan", item?.rowSpan?.takeIf { it > 0 })
            .put("columnSpan", item?.columnSpan?.takeIf { it > 0 })
            .put("actions", actions)
            .apply {
                if (!protectedText) {
                    put("inputLabel", localInputLabel(setText != null))
                    put("hintText", hintText.optionalText())
                    put("errorText", error.optionalText())
                    if (Build.VERSION.SDK_INT >= 28) {
                        put("paneTitle", paneTitle.optionalText())
                        put("tooltipText", tooltipText.optionalText())
                    }
                    if (Build.VERSION.SDK_INT >= 30) put("stateDescription", stateDescription.optionalText())
                }
            }
    }

    private fun AccessibilityNodeInfo.displayId(displays: DisplayManager): Int? {
        if (Build.VERSION.SDK_INT < 30) {
            return displays.displays.singleOrNull()?.displayId?.takeIf { it == Display.DEFAULT_DISPLAY }
        }
        val info = window ?: return null
        return try {
            info.displayId.takeIf { it >= 0 }
        } finally {
            info.recycle()
        }
    }

    private data class ScreenGeometry(val width: Int, val height: Int, val rotation: Int)

    private fun Display.screenGeometry(): ScreenGeometry? {
        val rotation = rotation
        val size = Point()
        getRealSize(size)
        return if (isValid && this.rotation == rotation && size.x > 0 && size.y > 0) {
            ScreenGeometry(size.x, size.y, rotation)
        } else {
            null
        }
    }

    private fun getLauncherApps(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val launcherPackage = request.requiredString("packageName", MAX_NODE_TEXT_LENGTH)
        val windowId = request.requiredInteger("windowId")
        withActiveRoot { it.requireWindow(launcherPackage, windowId) }
        val homeIntent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME)
        if (packageManager.queryIntentActivities(homeIntent, PackageManager.MATCH_DEFAULT_ONLY)
                .none { it.activityInfo?.packageName == launcherPackage }) {
            throw ElementRequestException("NOT_LAUNCHER", "请先回到手机桌面或应用抽屉，再点选应用图标")
        }

        val apps = JSONArray()
        val added = HashSet<Pair<String, String>>()
        var remainingBytes = MAX_LAUNCHER_APPS_BYTES
        val appIntent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        for (resolved in packageManager.queryIntentActivities(appIntent, 0)) {
            checkActive()
            val activity = resolved.activityInfo ?: continue
            if (!activity.exported) continue
            // 桌面可显示活动别名或应用名称，保留同包的两种标签以便精确匹配。
            val labels = listOf(resolved.loadLabel(packageManager), activity.applicationInfo.loadLabel(packageManager))
            for (value in labels) {
                val label = value.optionalText()?.trim()?.takeIf { it.isNotEmpty() } ?: continue
                if (!added.add(activity.packageName to label)) continue
                val app = JSONObject().put("packageName", activity.packageName).put("label", label)
                remainingBytes -= app.utf8Size() + 1
                if (remainingBytes < 0 || added.size > MAX_LAUNCHER_APPS) {
                    // 返回部分候选可能让桌面端把同名应用误判为唯一结果。
                    throw ElementRequestException("LAUNCHER_APPS_LIMIT", "可启动应用过多，请手动填写包名")
                }
                apps.put(app)
            }
        }
        checkActive()
        withActiveRoot { it.requireWindow(launcherPackage, windowId) }
        return JSONObject().put("apps", apps)
    }

    private fun resolveClick(request: JSONObject, checkActive: () -> Unit, perform: Boolean = false): JSONObject {
        val selector = Selector.parse(request.optJSONObject("selector"))
        val anchorText = request.optionalString("anchorText")
        val allowClickableAncestor = request.optionalBoolean("allowClickableAncestor")
        val checkTargetReady = request.optionalBoolean("checkTargetReady")
        val previewCandidates = !perform && request.optionalBoolean("previewCandidates")
        val expectedTarget = if (perform) {
            Selector.parse(request.optJSONObject("expectedTarget")).also {
                if (it.bounds == null) throw ElementRequestException("INVALID_SELECTOR", "执行点击时需提供已验证的目标坐标")
            }
        } else null
        return withActiveRoot { root ->
            val packageName = root.packageName.toString()
            val windowId = root.windowId
            if (perform || !request.isNull("packageName") || !request.isNull("windowId")) {
                root.requireWindow(request.requiredString("packageName", MAX_NODE_TEXT_LENGTH), request.requiredInteger("windowId"))
            }
            val displays = getSystemService(DisplayManager::class.java)
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val displayId = root.displayId(displays)
            val display = displayId?.let { displays.getDisplay(it) }
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口所在的屏幕")
            val screen = display.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val revision = revisionFor(windowId)
            val screenBounds = Rect(0, 0, screen.width, screen.height)
            val nodes = ArrayList<ClickScanNode>()
            val matches = ArrayList<Int>()
            val anchors = ArrayList<Int>()
            val path = if (previewCandidates) ArrayList<Int>() else null
            val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
            val withinBudget = {
                checkActive()
                SystemClock.elapsedRealtime() < deadline
            }
            try {
                // 工作流沿用语义节点匹配，采集新增的布局节点只保留树结构。
                val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, path = path) { node, index, parentIndex ->
                    val bounds = node.workflowBounds(screenBounds)
                    val clickableNode = if (bounds != null && node.supportsClick()) AccessibilityNodeInfo.obtain(node) else null
                    val scopeBoundary = anchorText != null && (node.isScrollable || node.collectionInfo != null)
                    val itemBoundary = anchorText != null && node.collectionItemInfo != null
                    nodes.add(ClickScanNode(parentIndex, clickableNode, scopeBoundary, itemBoundary, bounds?.let { it.top until it.bottom },
                        path = if (clickableNode != null) path?.toList() else null))
                    if (bounds != null && selector.matches(node)) matches.add(index)
                    if (bounds != null && anchorText != null && node.matchesAnchor(anchorText)) anchors.add(index)
                    true
                }
                val choices = if (anchorText == null) {
                    findClickChoices(nodes, matches, 0)
                } else {
                    findAnchoredClickChoices(nodes, matches, anchors.singleOrNull())
                }
                val canUseClickableAncestor = complete && choices.direct.isEmpty() && choices.ancestors.isNotEmpty()
                val usedClickableAncestor = allowClickableAncestor && canUseClickableAncestor
                val selected = if (usedClickableAncestor) choices.ancestors else choices.direct
                val readySelector = selector.takeUnless { usedClickableAncestor }

                if (expectedTarget != null) {
                    if (!complete) throw ElementRequestException("TREE_LIMIT", "窗口元素未读取完整，无法确认点击目标唯一")
                    if (anchorText != null && anchors.size != 1) {
                        throw if (anchors.isEmpty()) ElementRequestException("ANCHOR_NOT_FOUND", "当前页面未找到定位锚点")
                        else ElementRequestException("AMBIGUOUS_ANCHOR", "定位锚点匹配多个可见元素")
                    }
                    if (selected.size > 1) throw ElementRequestException("AMBIGUOUS_ELEMENT", "定位条件匹配多个可点击元素")
                    val target = selected.singleOrNull()?.let { nodes[it].clickableNode }
                        ?: throw ElementRequestException("ACTION_UNAVAILABLE", "当前页面没有匹配的可点击元素")
                    // 同窗口的列表也可能更新，执行前核对刚验证的目标及刷新后的属性。
                    if (!expectedTarget.matches(target) || !target.refresh() || !expectedTarget.matches(target) ||
                        target.workflowBounds(screenBounds) == null || !target.supportsClick() ||
                        !usedClickableAncestor && !selector.matches(target)) {
                        throw ElementRequestException("STALE_ELEMENT", "点击目标已变化，请重新验证定位")
                    }
                    val ready = if (checkTargetReady) checkReadyTarget(request, root, target, checkNotNull(displayId),
                        screen, "clickElement", readySelector, checkActive, performing = true) else null
                    requireStableWindow(packageName, windowId, displays, displayId, display, screen)
                    if (ready != null) requireForegroundPoint(windowId, checkNotNull(displayId), ready.point)
                    checkActive()
                    if (!target.performAction(AccessibilityNodeInfo.ACTION_CLICK)) {
                        throw ElementRequestException("ACTION_REJECTED", "Android 未接受该元素动作")
                    }
                    JSONObject().put("performed", true)
                } else {
                    val preview = JSONArray()
                    val ready = if (checkTargetReady && complete && selected.size == 1 && (anchorText == null || anchors.size == 1)) {
                        checkReadyTarget(request, root, checkNotNull(nodes[selected.single()].clickableNode),
                            checkNotNull(displayId), screen, "clickElement", readySelector, checkActive)
                    } else null
                    if (complete && !previewCandidates) {
                        for (index in selected.take(MAX_CLICK_PREVIEWS)) {
                            val node = nodes[index]
                            val target = checkNotNull(node.clickableNode)
                            preview.put(if (ready == null) target.toJson(index, node.parentIndex)
                                else target.toCaptureJson(index, node.parentIndex, ready.path.lastOrNull() ?: -1, ready.path))
                        }
                    }
                    requireStableWindow(packageName, windowId, displays, displayId, display, screen)
                    checkActive()
                    val result = root.treeResult(displayId, screen, preview)
                        .put("matchedCount", matches.size)
                        .put("clickableCount", selected.size)
                        .put("usedClickableAncestor", usedClickableAncestor)
                        .put("canUseClickableAncestor", canUseClickableAncestor)
                        .put("anchorMatchCount", if (anchorText == null) JSONObject.NULL else anchors.size)
                        .put("truncated", !complete)
                        .put("readyTargetKey", ready?.key)
                    if (previewCandidates) {
                        val candidates = if (complete) selected.map { index ->
                            val node = nodes[index]
                            LocatorCandidate(index, node.parentIndex, checkNotNull(node.path), checkNotNull(node.clickableNode).locatorIdentity())
                        } else emptyList()
                        startLocatorPreview(root, checkNotNull(displayId), screen, revision, result, candidates, checkActive)
                    } else result
                }
            } finally {
                nodes.forEach { it.clickableNode?.recycle() }
            }
        }
    }

    private fun requireStableWindow(
        packageName: String, windowId: Int, displays: DisplayManager, displayId: Int?, display: Display, screen: ScreenGeometry,
    ) = withActiveRoot { current ->
        current.requireWindow(packageName, windowId)
        if (current.displayId(displays) != displayId || display.screenGeometry() != screen) {
            throw ElementRequestException("STALE_WINDOW", "窗口所在屏幕或方向已变化，请重新验证定位")
        }
    }

    private fun resolveWorkflowCandidates(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val action = request.requiredString("action", 32)
        if (action !in setOf("clickElement", "setText", "waitElement", "swipe")) {
            throw ElementRequestException("INVALID_ACTION", "不支持该工作流定位动作")
        }
        val click = action == "clickElement"
        val input = request.optJSONArray("candidates")
        if (input == null || input.length() !in 1..MAX_WORKFLOW_CANDIDATES) {
            throw ElementRequestException("INVALID_SELECTOR", "请提供 1 至 $MAX_WORKFLOW_CANDIDATES 个定位候选")
        }
        val candidates = (0 until input.length()).map { index ->
            val candidate = input.optJSONObject(index)
                ?: throw ElementRequestException("INVALID_SELECTOR", "定位候选须为 JSON 对象")
            val anchor = candidate.optionalString("anchorText")
            if (anchor != null && !click) throw ElementRequestException("INVALID_SELECTOR", "仅点击定位支持行标题锚点")
            WorkflowCandidate(Selector.parse(candidate.optJSONObject("selector")), anchor)
        }
        val expected = Selector.parse(request.optJSONObject("expectedTarget"))
        if (expected.bounds == null) throw ElementRequestException("INVALID_SELECTOR", "定位需提供原点选元素的边界")
        val packageName = request.requiredString("packageName", MAX_NODE_TEXT_LENGTH)
        val windowId = request.requiredInteger("windowId")

        return withActiveRoot { root ->
            root.requireWindow(packageName, windowId)
            val displays = getSystemService(DisplayManager::class.java)
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val displayId = root.displayId(displays)
            val display = displayId?.let { displays.getDisplay(it) }
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口所在的屏幕")
            val screen = display.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val screenBounds = Rect(0, 0, screen.width, screen.height)
            val nodes = ArrayList<ClickScanNode>()
            val anchors = candidates.mapNotNull { it.anchorText }.distinct().associateWith { ArrayList<Int>() }
            val matches = candidates.map { ArrayList<Int>() }
            val path = ArrayList<Int>()
            var target: AccessibilityNodeInfo? = null
            var targetIndex = -1
            var targetParent = -1
            var targetPath = emptyList<Int>()
            var ambiguousTarget = false
            val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
            val withinBudget = {
                checkActive()
                SystemClock.elapsedRealtime() < deadline
            }
            try {
                // 候选共用一次完整扫描，仅保留待核验目标的节点引用。
                val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, path = path) { node, index, parentIndex ->
                    val bounds = node.workflowBounds(screenBounds)
                    val clickable = click && bounds != null && node.supportsClick()
                    if (click) {
                        nodes.add(ClickScanNode(parentIndex, null,
                            anchors.isNotEmpty() && (node.isScrollable || node.collectionInfo != null),
                            anchors.isNotEmpty() && node.collectionItemInfo != null,
                            bounds?.let { it.top until it.bottom }, clickable))
                    }
                    if (bounds != null) {
                        val actionable = if (click) clickable else node.isEnabled && node.supportsResolvedAction(action)
                        if (click || actionable) {
                            candidates.forEachIndexed { candidateIndex, candidate ->
                                if (candidate.selector.matches(node)) matches[candidateIndex].add(index)
                            }
                        }
                        for ((label, indices) in anchors) {
                            if (node.matchesAnchor(label)) indices.add(index)
                        }
                        if (actionable && !ambiguousTarget && expected.bounds == bounds && expected.matches(node)) {
                            if (target == null) {
                                target = AccessibilityNodeInfo.obtain(node)
                                targetIndex = index
                                targetParent = parentIndex
                                targetPath = path.toList()
                            } else {
                                ambiguousTarget = true
                            }
                        }
                    }
                    true
                }
                val chosen = if (!complete || target == null || ambiguousTarget) -1 else candidates.indices.firstOrNull { index ->
                    checkActive()
                    val anchor = candidates[index].anchorText
                    val selected = when {
                        !click -> matches[index]
                        anchor == null -> findClickChoices(nodes, matches[index], 0).direct
                        else -> findAnchoredClickChoices(nodes, matches[index], anchors[anchor]?.singleOrNull()).direct
                    }
                    selected.singleOrNull() == targetIndex
                } ?: -1
                val preview = JSONArray()
                val result = root.treeResult(displayId, screen, preview).put("candidateIndex", chosen)
                    .put("truncated", !complete).put("supportsElementResolution", true)
                if (chosen >= 0) {
                    val node = checkNotNull(target)
                    val candidate = candidates[chosen]
                    val confirmed = if (click) node.refresh() && node.isVisibleToUser && node.supportsClick()
                        else node.refresh() && node.matchesResolvedElement(candidate.selector, action, screenBounds)
                    if (!confirmed || !expected.matches(node) || !candidate.selector.matches(node)) {
                        throw ElementRequestException("STALE_ELEMENT", "原点选元素已变化，请重新点选")
                    }
                    preview.put(node.toCaptureJson(targetIndex, targetParent, targetPath.lastOrNull() ?: -1, targetPath))
                    result.put("matchedCount", matches[chosen].size)
                    if (click) {
                        result.put("clickableCount", 1)
                        candidate.anchorText?.let { result.put("anchorMatchCount", anchors[it]?.size) }
                    }
                }
                requireStableWindow(packageName, windowId, displays, displayId, display, screen)
                checkActive()
                result
            } finally {
                target?.recycle()
            }
        }
    }

    private data class WorkflowCandidate(val selector: Selector, val anchorText: String?)

    private fun AccessibilityNodeInfo.supportsClick() =
        isEnabled && actionList.any { it.id == AccessibilityNodeInfo.ACTION_CLICK }

    private fun AccessibilityNodeInfo.matchesAnchor(anchorText: String) =
        !isPassword && (Build.VERSION.SDK_INT < 34 || !isAccessibilityDataSensitive) &&
            (text?.toString() == anchorText || contentDescription?.toString() == anchorText)

    private data class ClickScanNode(
        val parentIndex: Int,
        val clickableNode: AccessibilityNodeInfo?,
        val scopeBoundary: Boolean,
        val itemBoundary: Boolean,
        val verticalRange: IntRange?,
        val canClick: Boolean = clickableNode != null,
        val path: List<Int>? = null,
    )

    private data class ClickChoices(val direct: List<Int> = emptyList(), val ancestors: List<Int> = emptyList())

    private fun findAnchoredClickChoices(nodes: List<ClickScanNode>, matches: List<Int>, anchor: Int?): ClickChoices {
        if (anchor == null) return ClickChoices()
        val anchorRange = nodes[anchor].verticalRange ?: return ClickChoices()
        var scope: Int = anchor
        // 有列表项语义时允许穿过深层包装，始终在最近列表边界内按视觉行核对。
        repeat(MAX_POINT_DEPTH + 1) { depth ->
            if (scope <= 0 || nodes[scope].scopeBoundary) return ClickChoices()
            val item = nodes[scope].itemBoundary
            if (depth < MAX_CLICK_ANCHOR_SCOPES || item) {
                val choices = findClickChoices(nodes, matches, scope) { target ->
                    isWithinClickScope(nodes, anchor, target) || isWithinClickScope(nodes, target, anchor) ||
                        nodes[target].verticalRange?.let { it.first <= anchorRange.last && anchorRange.first <= it.last } == true
                }
                if (item || choices.direct.isNotEmpty() || choices.ancestors.isNotEmpty()) return choices
            }
            scope = nodes[scope].parentIndex
        }
        return ClickChoices()
    }

    private fun isWithinClickScope(nodes: List<ClickScanNode>, index: Int, scope: Int): Boolean {
        var current = index
        while (current > scope) current = nodes[current].parentIndex
        return current == scope
    }

    private fun findClickChoices(
        nodes: List<ClickScanNode>, matches: List<Int>, scope: Int, canUseTarget: (Int) -> Boolean = { true },
    ): ClickChoices {
        val scoped = if (scope == 0) matches else matches.filter { isWithinClickScope(nodes, it, scope) && canUseTarget(it) }
        val direct = scoped.filter { nodes[it].canClick }
        if (direct.isNotEmpty()) return ClickChoices(direct = direct)

        val ancestors = scoped.mapNotNull { index ->
            var parent = nodes[index].parentIndex
            while (parent > 0 && parent >= scope && !nodes[parent].scopeBoundary) {
                if (nodes[parent].canClick) break
                parent = nodes[parent].parentIndex
            }
            parent.takeIf {
                it > 0 && it >= scope && !nodes[it].scopeBoundary && nodes[it].canClick && canUseTarget(it)
            }
        }.distinct()
        return ClickChoices(ancestors = ancestors)
    }

    private fun resolveElement(request: JSONObject, checkActive: () -> Unit, performSetText: Boolean = false): JSONObject {
        val action = request.requiredString("action", 32)
        if (action != "setText" && action != "waitElement" && action != "swipe") {
            throw ElementRequestException("INVALID_ACTION", "不支持该元素定位动作")
        }
        val checkTargetReady = request.optionalBoolean("checkTargetReady")
        val previewCandidates = !performSetText && request.optionalBoolean("previewCandidates")
        if (checkTargetReady && action == "waitElement") {
            throw ElementRequestException("INVALID_ACTION", "独立等待无需检查动作就绪状态")
        }
        val selector = Selector.parse(request.optJSONObject("selector"))
        val expectedDisplay = request.optionalIndex("displayId")
        val expectedTarget = if (performSetText) Selector.parse(request.optJSONObject("expectedTarget")).also {
            if (it.bounds == null) throw ElementRequestException("INVALID_SELECTOR", "输入前需提供已验证的元素边界")
        } else null
        val arguments = if (performSetText) request.setTextArguments() else null
        return withActiveRoot { root ->
            val packageName = root.packageName.toString()
            val windowId = root.windowId
            if (performSetText || !request.isNull("packageName") || !request.isNull("windowId")) {
                root.requireWindow(request.requiredString("packageName", MAX_NODE_TEXT_LENGTH), request.requiredInteger("windowId"))
            }
            val displays = getSystemService(DisplayManager::class.java)
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val displayId = root.displayId(displays)
            if (expectedDisplay != null && displayId != expectedDisplay) {
                throw ElementRequestException("STALE_WINDOW", "窗口所在屏幕已变化，请重新验证定位")
            }
            val display = displayId?.let { displays.getDisplay(it) }
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口所在的屏幕")
            val screen = display.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认该窗口的屏幕坐标")
            val revision = revisionFor(windowId)
            val screenBounds = Rect(0, 0, screen.width, screen.height)
            val candidates = if (previewCandidates) ArrayList<LocatorCandidate>() else null
            val path = if (previewCandidates) ArrayList<Int>() else null
            var target: AccessibilityNodeInfo? = null
            var targetIndex = -1
            var targetParent = -1
            var matchedCount = 0
            val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
            val withinBudget = {
                checkActive()
                SystemClock.elapsedRealtime() < deadline
            }
            try {
                // 工作流定位不使用浏览树的节点上限，动作能力参与匹配和唯一性判断。
                val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, path = path) { node, index, parentIndex ->
                    if (node.matchesResolvedElement(selector, action, screenBounds)) {
                        matchedCount++
                        candidates?.add(LocatorCandidate(index, parentIndex, checkNotNull(path).toList(), node.locatorIdentity()))
                        if (matchedCount == 1) {
                            target = AccessibilityNodeInfo.obtain(node)
                            targetIndex = index
                            targetParent = parentIndex
                        } else {
                            target?.recycle()
                            target = null
                        }
                    }
                    true
                }
                if (performSetText) {
                    if (!complete) throw ElementRequestException("TREE_LIMIT", "窗口元素未读取完整，无法确认输入目标唯一")
                    if (matchedCount > 1) throw ElementRequestException("AMBIGUOUS_ELEMENT", "定位条件匹配多个可输入元素")
                    if (target == null) throw ElementRequestException("ELEMENT_NOT_FOUND", "未找到匹配的可输入元素")
                }
                val verified = target.takeIf { complete }
                if (verified != null && (!verified.refresh() || !verified.matchesResolvedElement(selector, action, screenBounds) ||
                        expectedTarget?.matches(verified) == false)) {
                    throw ElementRequestException("STALE_ELEMENT", "元素已变化，请重新验证定位")
                }
                val ready = if (checkTargetReady && verified != null) checkReadyTarget(request, root, verified, checkNotNull(displayId),
                    screen, action, selector, checkActive, performing = performSetText) else null
                requireStableWindow(packageName, windowId, displays, displayId, display, screen)
                checkActive()
                if (performSetText && verified != null) {
                    if (ready != null) requireForegroundPoint(windowId, checkNotNull(displayId), ready.point)
                    performTextInput(request, verified, checkNotNull(arguments), packageName, checkNotNull(displayId), screen, checkActive)
                } else {
                    val nodes = JSONArray()
                    if (verified != null && !previewCandidates) nodes.put(if (ready == null) verified.toJson(targetIndex, targetParent)
                        else verified.toCaptureJson(targetIndex, targetParent, ready.path.lastOrNull() ?: -1, ready.path))
                    val result = root.treeResult(displayId, screen, nodes).put("supportsElementResolution", true)
                        .put("matchedCount", matchedCount).put("truncated", !complete)
                        .put("readyTargetKey", ready?.key)
                    if (candidates != null) startLocatorPreview(root, checkNotNull(displayId), screen, revision, result,
                        if (complete) candidates else emptyList(), checkActive) else result
                }
            } finally {
                target?.recycle()
            }
        }
    }

    private fun AccessibilityNodeInfo.matchesResolvedElement(selector: Selector, action: String, screenBounds: Rect): Boolean {
        return isEnabled && workflowBounds(screenBounds) != null && supportsResolvedAction(action) && selector.matches(this)
    }

    private fun AccessibilityNodeInfo.workflowBounds(screenBounds: Rect): Rect? =
        if (isImportantForAccessibility && isVisibleToUser) bounds().takeIf { !it.isEmpty && Rect.intersects(it, screenBounds) } else null

    private fun AccessibilityNodeInfo.supportsResolvedAction(action: String): Boolean = when (action) {
        "setText" -> supportsSetText()
        "swipe" -> isScrollable
        else -> true
    }

    private fun performElementAction(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val action = request.requiredString("action", 32)
        if (action == "click" && request.optionalBoolean("useClickResolution")) {
            return resolveClick(request, checkActive, perform = true)
        }
        if (action == "setText") return resolveElement(request, checkActive, performSetText = true)
        val packageName = request.requiredString("packageName", MAX_NODE_TEXT_LENGTH)
        val windowId = request.requiredInteger("windowId")
        val expectedDisplay = request.optionalIndex("displayId")
        val selector = Selector.parse(request.optJSONObject("selector"))
        val expectedTarget = Selector.parse(request.optJSONObject("expectedTarget"))
        if (expectedTarget.bounds == null) throw ElementRequestException("INVALID_SELECTOR", "执行前需提供已验证的元素边界")
        val actionId = when (action) {
            "click" -> AccessibilityNodeInfo.ACTION_CLICK
            "longClick" -> AccessibilityNodeInfo.ACTION_LONG_CLICK
            "scrollForward" -> AccessibilityNodeInfo.ACTION_SCROLL_FORWARD
            "scrollBackward" -> AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD
            else -> throw ElementRequestException("INVALID_ACTION", "不支持该元素动作")
        }
        return withWindowRoot(windowId, expectedDisplay, foreground = true) { root, displayId ->
            root.requireWindow(packageName, windowId)
            val display = getSystemService(DisplayManager::class.java)?.getDisplay(displayId)
            val screen = display?.screenGeometry()
                ?: throw ElementRequestException("SCREEN_GEOMETRY_UNAVAILABLE", "无法确认所选窗口的屏幕坐标")
            val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
            var match: AccessibilityNodeInfo? = null
            try {
                val withinBudget = {
                    checkActive()
                    SystemClock.elapsedRealtime() < deadline
                }
                val complete = visitNodes(root, MAX_CAPTURE_NODES, MAX_CAPTURE_DEPTH, withinBudget, requireReadable = true) { node, _, _ ->
                    if (node.isVisibleToUser && selector.matches(node)) {
                        if (match != null) throw ElementRequestException("AMBIGUOUS_ELEMENT", "选择器匹配多个可见元素")
                        match = AccessibilityNodeInfo.obtain(node)
                    }
                    true
                }
                if (!complete) throw ElementRequestException("TREE_LIMIT", "窗口元素过多，无法确认定位结果唯一")
                val target = match ?: throw ElementRequestException("ELEMENT_NOT_FOUND", "未找到匹配的可见元素")
                if (!target.refresh() || !target.isVisibleToUser || !selector.matches(target) || !expectedTarget.matches(target)) {
                    throw ElementRequestException("STALE_ELEMENT", "元素已变化，请重新读取元素树")
                }
                if (!target.isEnabled || target.actionList.none { it.id == actionId }) {
                    throw ElementRequestException("ACTION_UNAVAILABLE", "当前元素不支持该动作")
                }

                // 扫描期间前台可能切换，因此在执行动作前再次核对活动窗口。
                withWindowRoot(windowId, displayId, foreground = true) { current, _ ->
                    current.requireWindow(packageName, windowId)
                    if (display.screenGeometry() != screen) {
                        throw ElementRequestException("STALE_WINDOW", "窗口所在屏幕或方向已变化，请重新读取元素")
                    }
                }
                checkActive()
                if (!target.performAction(actionId)) {
                    throw ElementRequestException("ACTION_REJECTED", "Android 未接受该元素动作")
                }
            } finally {
                match?.recycle()
            }
            JSONObject().put("performed", true)
        }
    }

    private fun JSONObject.setTextArguments(): Bundle {
        val text = opt("text") as? String
        if (text == null || text.length > MAX_INPUT_LENGTH) {
            throw ElementRequestException("BAD_REQUEST", "输入文字必须为不超过 4096 字符的字符串")
        }
        return Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text) }
    }

    private class KeyboardInput(
        val id: String, val target: AccessibilityNodeInfo, val packageName: String, val displayId: Int,
        val screen: ScreenGeometry, val value: String, val dismissSelector: Selector?,
        val expiresAt: Long,
    ) {
        val windowId = target.windowId
        val resourceId = target.viewIdResourceName
        val className = target.className?.toString()
        val uniqueId = target.captureUniqueId()
        var systemActionSent = false
        var appActionSent = false

        fun hasExpectedValue(): Boolean {
            if (!target.refresh() || !target.isVisibleToUser) return false
            if (target.windowId != windowId || target.packageName?.toString() != packageName ||
                target.viewIdResourceName != resourceId || target.className?.toString() != className ||
                target.captureUniqueId() != uniqueId || target.hasProtectedText()) {
                throw ElementRequestException("STALE_ELEMENT", "输入框已变化或无法读取，已停止收起键盘")
            }
            return if (target.isShowingHintText) value.isEmpty() else target.text?.toString().orEmpty() == value
        }
    }

    private fun releaseKeyboardInput() {
        handler.removeCallbacks(keyboardInputTimeout)
        keyboardInput?.target?.recycle()
        keyboardInput = null
    }

    private fun performTextInput(
        request: JSONObject, target: AccessibilityNodeInfo, arguments: Bundle, packageName: String,
        displayId: Int, screen: ScreenGeometry, checkActive: () -> Unit,
    ): JSONObject {
        val pending = if (request.optionalBoolean("dismissKeyboardAfterInput")) {
            val selector = if (request.isNull("keyboardDismissSelector")) null
                else Selector.parse(request.optJSONObject("keyboardDismissSelector")).also {
                    if (it.className != null || it.bounds != null || it.inputLabel != null) {
                        throw ElementRequestException("INVALID_SELECTOR", "应用键盘收起条件只支持资源 ID、文本和内容描述")
                    }
                    if (it.text.isKeyboardSubmission() || it.contentDescription.isKeyboardSubmission() || it.matches(target)) {
                        throw ElementRequestException("INVALID_SELECTOR", "请选择专用收起按钮，不能使用输入框或可能提交内容的按钮")
                    }
                }
            if (target.hasProtectedText() || target.packageName?.toString() != packageName) {
                throw ElementRequestException("INPUT_VALUE_UNAVAILABLE", "无法读取该输入框的真实内容，请关闭输入后收起键盘选项")
            }
            val value = arguments.getCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE).toString()
            KeyboardInput(UUID.randomUUID().toString().replace("-", ""), AccessibilityNodeInfo.obtain(target),
                packageName, displayId, screen, value, selector, SystemClock.elapsedRealtime() + KEYBOARD_INPUT_TTL_MS)
        } else null
        releaseKeyboardInput()
        try {
            checkActive()
            if (!target.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, arguments)) {
                throw ElementRequestException("ACTION_REJECTED", "Android 未接受该元素动作")
            }
            if (pending != null) {
                keyboardInput = pending
                handler.postDelayed(keyboardInputTimeout, KEYBOARD_INPUT_TTL_MS)
            }
            return JSONObject().put("performed", true).put("keyboardInputId", pending?.id)
        } finally {
            if (pending != null && keyboardInput !== pending) pending.target.recycle()
        }
    }

    private fun completeInputKeyboard(request: JSONObject, checkActive: () -> Unit): JSONObject {
        val id = request.requiredString("keyboardInputId", 32)
        val input = keyboardInput?.takeIf { it.id == id }
            ?: throw ElementRequestException("KEYBOARD_INPUT_EXPIRED", "未找到待核验的输入动作或已过期")
        val checkPending = {
            checkActive()
            if (SystemClock.elapsedRealtime() >= input.expiresAt) {
                throw ElementRequestException("KEYBOARD_INPUT_EXPIRED", "未能在规定时间内核验输入值和键盘状态")
            }
        }
        val waiting = JSONObject().put("state", "pending")
        try {
            val result = withListedWindows { displays ->
                checkPending()
                val windows = displays.firstOrNull { it.first == input.displayId }?.second ?: return@withListedWindows waiting
                val app = windows.keyboardApplication(input.windowId) ?: return@withListedWindows waiting
                val root = app.root ?: return@withListedWindows waiting
                try {
                    root.requireWindow(input.packageName, input.windowId)
                    val screen = getSystemService(DisplayManager::class.java)?.getDisplay(input.displayId)?.screenGeometry()
                        ?: return@withListedWindows waiting
                    if (screen != input.screen) throw ElementRequestException("STALE_WINDOW", "屏幕方向或尺寸已变化，已停止收起键盘")
                    if (!input.hasExpectedValue()) return@withListedWindows waiting

                    val ime = windows.visibleInputMethods(app, screen)
                    if (ime.isNotEmpty()) {
                        if (!input.systemActionSent) {
                            if (!app.isFocused) return@withListedWindows waiting
                            val (window, _) = ime.singleOrNull()
                                ?: throw ElementRequestException("AMBIGUOUS_KEYBOARD", "无法确认唯一的系统键盘，已停止收起")
                            if (!input.target.isFocused) {
                                val focused = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return@withListedWindows waiting
                                try {
                                    if (focused != input.target) {
                                        throw ElementRequestException("KEYBOARD_FOCUS_CHANGED", "系统键盘的输入焦点不在原输入框，已停止收起")
                                    }
                                } finally {
                                    focused.recycle()
                                }
                            }
                            dismissSystemKeyboard(input, window.id, checkPending)
                        }
                        return@withListedWindows waiting
                    }

                    if (!app.isActive) return@withListedWindows waiting
                    val selector = input.dismissSelector
                    if (selector != null && dismissAppKeyboard(input, root, selector, checkPending)) return@withListedWindows waiting
                    if (!input.hasExpectedValue()) return@withListedWindows waiting
                    val dismissal = when {
                        input.systemActionSent && input.appActionSent -> "systemAndApp"
                        input.systemActionSent -> "system"
                        input.appActionSent -> "app"
                        else -> "none"
                    }
                    JSONObject().put("state", "complete").put("dismissal", dismissal)
                } finally {
                    root.recycle()
                }
            }
            if (result !== waiting) releaseKeyboardInput()
            return result
        } catch (error: Exception) {
            releaseKeyboardInput()
            throw error
        }
    }

    private fun List<AccessibilityWindowInfo>.keyboardApplication(windowId: Int): AccessibilityWindowInfo? {
        if (any { it.id != windowId && it.isActive && it.type != AccessibilityWindowInfo.TYPE_INPUT_METHOD }) {
            throw ElementRequestException("STALE_WINDOW", "输入所在窗口已离开前台，已停止收起键盘")
        }
        val inputMethodActive = any { it.type == AccessibilityWindowInfo.TYPE_INPUT_METHOD && it.isActive }
        return firstOrNull { it.id == windowId && (it.isActive || it.isFocused && inputMethodActive) }
    }

    private fun List<AccessibilityWindowInfo>.visibleInputMethods(
        app: AccessibilityWindowInfo, screen: ScreenGeometry,
    ): List<Pair<AccessibilityWindowInfo, Rect>> {
        val screenBounds = Rect(0, 0, screen.width, screen.height)
        return mapNotNull { window ->
            if (window.type != AccessibilityWindowInfo.TYPE_INPUT_METHOD || window.layer <= app.layer) return@mapNotNull null
            val bounds = Rect().also(window::getBoundsInScreen)
            if (bounds.intersect(screenBounds)) window to bounds else null
        }
    }

    private fun dismissSystemKeyboard(input: KeyboardInput, imeWindowId: Int, checkActive: () -> Unit) {
        // 输入值和焦点核验结束后再读取一次窗口，避免返回键落在已关闭键盘的应用上。
        withListedWindows { displays ->
            val windows = displays.firstOrNull { it.first == input.displayId }?.second ?: return@withListedWindows
            val app = windows.keyboardApplication(input.windowId)?.takeIf { it.isFocused } ?: return@withListedWindows
            val (window, bounds) = windows.visibleInputMethods(app, input.screen).singleOrNull()
                ?.takeIf { it.first.id == imeWindowId } ?: return@withListedWindows
            val point = Point(bounds.centerX(), bounds.centerY())
            if (app.type != AccessibilityWindowInfo.TYPE_APPLICATION || input.displayId != Display.DEFAULT_DISPLAY ||
                displays.any { (display, items) -> display != input.displayId && items.any { it.isFocused } } ||
                windows.any { it.layer > window.layer && it.covers(point) }) {
                throw ElementRequestException("KEYBOARD_NOT_FOREGROUND", "无法确认系统键盘位于可操作的前台，已停止收起")
            }
            checkActive()
            input.systemActionSent = true
            if (!performGlobalAction(GLOBAL_ACTION_BACK)) {
                throw ElementRequestException("KEYBOARD_ACTION_REJECTED", "Android 未接受收起系统键盘的操作")
            }
        }
    }

    private fun dismissAppKeyboard(
        input: KeyboardInput, root: AccessibilityNodeInfo, selector: Selector, checkActive: () -> Unit,
    ): Boolean {
        val deadline = SystemClock.elapsedRealtime() + CLICK_SEARCH_MS
        var match: AccessibilityNodeInfo? = null
        try {
            val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, {
                checkActive()
                SystemClock.elapsedRealtime() < deadline
            }, requireReadable = true) { node, _, _ ->
                if (node.isVisibleToUser && selector.matches(node)) {
                    if (match != null) throw ElementRequestException("AMBIGUOUS_KEYBOARD", "应用键盘收起按钮匹配多个可见元素")
                    match = AccessibilityNodeInfo.obtain(node)
                }
                true
            }
            if (!complete) return true
            val control = match ?: return false
            if (input.appActionSent) return true
            val path = pathFromRelatedScope(root, control, checkActive)
                ?: throw ElementRequestException("STALE_ELEMENT", "无法确认应用键盘收起按钮的路径")
            val bounds = control.bounds()
            val visible = Rect(bounds)
            if (!visible.intersect(Rect(0, 0, input.screen.width, input.screen.height))) {
                throw ElementRequestException("KEYBOARD_NOT_FOREGROUND", "应用键盘收起按钮已移出屏幕")
            }
            val point = findRelatedForegroundPoint(root, input.displayId, input.screen, path, visible, null, checkActive)
            return withWindowRoot(input.windowId, input.displayId, foreground = true) { current, _ ->
                current.requireWindow(input.packageName, input.windowId)
                if (getSystemService(DisplayManager::class.java)?.getDisplay(input.displayId)?.screenGeometry() != input.screen) {
                    throw ElementRequestException("STALE_WINDOW", "屏幕方向或尺寸已变化，已停止收起键盘")
                }
                withNodePath(current, path, checkActive) { node ->
                    if (node != control || node == input.target || node.windowId != input.windowId || !node.refresh() ||
                        node.packageName?.toString() != input.packageName || !node.isVisibleToUser || !node.isEnabled ||
                        !selector.matches(node) || node.bounds() != bounds || node.hasProtectedText() || node.isEditable ||
                        node.supportsSetText() || node.text.isKeyboardSubmission() || node.contentDescription.isKeyboardSubmission() ||
                        node.actionList.none { it.id == AccessibilityNodeInfo.ACTION_CLICK }) {
                        throw ElementRequestException("KEYBOARD_ACTION_UNAVAILABLE", "只可点击唯一可见的应用键盘专用收起按钮")
                    }
                    requireForegroundPoint(input.windowId, input.displayId, point)
                    checkActive()
                    if (input.hasExpectedValue()) {
                        input.appActionSent = true
                        if (!node.performAction(AccessibilityNodeInfo.ACTION_CLICK)) {
                            throw ElementRequestException("KEYBOARD_ACTION_REJECTED", "应用未接受收起数字键盘的操作")
                        }
                    }
                    true
                }
            }
        } finally {
            match?.recycle()
        }
    }

    private fun CharSequence?.isKeyboardSubmission(): Boolean =
        this?.toString()?.trim()?.lowercase()?.let { it in KEYBOARD_SUBMISSION_LABELS } == true

    private inline fun <T> withActiveRoot(action: (AccessibilityNodeInfo) -> T): T {
        val root = rootInActiveWindow
            ?: throw ElementRequestException("WINDOW_UNAVAILABLE", "没有可读取的活动窗口")
        return try {
            if (root.packageName.isNullOrBlank() || root.windowId < 0) {
                throw ElementRequestException("WINDOW_UNAVAILABLE", "没有可确认身份的活动窗口")
            }
            action(root)
        } finally {
            root.recycle()
        }
    }

    private fun AccessibilityNodeInfo.requireWindow(expectedPackageName: String, expectedWindowId: Int) {
        if (windowId != expectedWindowId || packageName.toString() != expectedPackageName) {
            throw ElementRequestException("STALE_WINDOW", "活动窗口已变化，请重新读取元素树")
        }
    }

    private data class WorkflowPopupRule(val id: String, val popup: Selector, val dismiss: Selector?, val popupAnchor: Selector?)

    private data class WorkflowPageWindow(
        val window: AccessibilityWindowInfo,
        val packageName: String,
        val title: String,
        val rootKey: String,
        val bounds: Rect,
        val modalRoot: Boolean,
        val titleAnchored: Boolean = false,
        val ambiguousModal: Boolean = false,
    ) {
        val isFocused: Boolean get() = window.isActive || window.isFocused
    }

    private data class WorkflowPopupMatch(val rule: WorkflowPopupRule, val targetKey: String, val path: List<Int>)

    private data class WorkflowPopup(
        val key: String, val packageName: String, val title: String, val windowTitle: String,
        val windowId: Int, val displayId: Int, val path: List<Int>, val match: WorkflowPopupMatch?,
        val titleAnchor: String? = null,
        val manualOnly: Boolean = false,
        val manualRuleId: String? = null,
    ) {
        fun toJson() = JSONObject().put("key", key).put("packageName", packageName).put("title", title)
            .put("windowId", windowId).put("displayId", displayId).put("ruleId", manualRuleId ?: match?.rule?.id ?: JSONObject.NULL)
            .put("manualOnly", manualOnly).put("scopePath", if (match == null && !manualOnly) JSONObject.NULL else JSONArray(path))
    }

    private data class WorkflowPopupState(
        val activePackage: String?, val page: JSONObject?, val popup: WorkflowPopup?, val pageWindowId: Int? = null,
        val activeWindowId: Int? = null, val activeDisplayId: Int? = null,
    )

    private fun workflowPopup(request: JSONObject, checkActive: () -> Unit, dismiss: Boolean = false): JSONObject {
        val packageName = request.requiredString("packageName", MAX_NODE_TEXT_LENGTH)
        val pageWindowId = request.optionalIndex("expectedPageWindowId")
        val values = if (request.isNull("rules")) JSONArray() else request.optJSONArray("rules")
        if (values == null || values.length() > MAX_WORKFLOW_POPUP_RULES) {
            throw ElementRequestException("BAD_REQUEST", "弹窗规则列表无效或超过条数上限")
        }
        val ids = HashSet<String>()
        val rules = List(values.length()) { index ->
            val value = values.optJSONObject(index) ?: throw ElementRequestException("BAD_REQUEST", "弹窗规则必须为对象")
            val id = value.requiredString("id", 128)
            if (!ids.add(id)) throw ElementRequestException("BAD_REQUEST", "弹窗规则标识必须唯一")
            val close = if (value.isNull("dismiss")) null else value.workflowPopupSelector("dismiss")
            val anchor = if (value.isNull("popupAnchor")) null else value.workflowPopupSelector("popupAnchor")
            if ((close == null) == (anchor == null)) {
                throw ElementRequestException("INVALID_SELECTOR", "弹窗规则须设置专用关闭控件或用于仅识别的第二个锚点")
            }
            WorkflowPopupRule(id, value.workflowPopupSelector("popup"), close, anchor)
        }
        val state = observeWorkflowPopup(packageName, pageWindowId, rules, checkActive)
        if (!dismiss) return JSONObject().put("activePackage", state.activePackage ?: JSONObject.NULL)
            .put("activeWindowId", state.activeWindowId ?: JSONObject.NULL).put("activeDisplayId", state.activeDisplayId ?: JSONObject.NULL)
            .put("page", state.page ?: JSONObject.NULL).put("popup", state.popup?.toJson() ?: JSONObject.NULL)

        val key = request.requiredString("popupKey", 128)
        val ruleId = request.requiredString("ruleId", 128)
        val popup = state.popup ?: throw popupNotReady()
        if (popup.manualOnly || rules.any { it.id == ruleId && it.dismiss == null }) {
            throw ElementRequestException("ACTION_REJECTED", "该弹层须在手机上人工处理")
        }
        if (popup.packageName != packageName || state.activePackage != packageName ||
            (pageWindowId != null && state.pageWindowId != null && state.pageWindowId != pageWindowId) ||
            popup.key != key || popup.match?.rule?.id != ruleId) throw popupNotReady()
        var dispatched = false
        return try {
            dismissWorkflowPopup(popup, rules, checkActive) { dispatched = true }
        } catch (error: ElementRequestException) {
            if (dispatched) throw error
            checkActive()
            throw popupNotReady()
        }
    }

    private fun JSONObject.workflowPopupSelector(name: String): Selector {
        val selector = Selector.parse(optJSONObject(name))
        if (selector.bounds != null || selector.inputLabel != null ||
            listOf(selector.resourceId, selector.text, selector.contentDescription).none { !it.isNullOrBlank() }) {
            throw ElementRequestException("INVALID_SELECTOR", "弹窗规则须提供文本、资源 ID 或内容说明")
        }
        return selector
    }

    private fun observeWorkflowPopup(
        packageName: String, expectedPageWindowId: Int?, rules: List<WorkflowPopupRule>, checkActive: () -> Unit,
    ): WorkflowPopupState = withListedWindows { displays ->
        val displayId = Display.DEFAULT_DISPLAY
        val screen = getSystemService(DisplayManager::class.java)?.getDisplay(displayId)?.screenGeometry()
        val windows = displays.firstOrNull { it.first == displayId }?.second.orEmpty()
        if (screen == null) return@withListedWindows WorkflowPopupState(null, null, null)
        val screenBounds = Rect(0, 0, screen.width, screen.height)
        val entries = windows.asSequence().filter {
            it.type == AccessibilityWindowInfo.TYPE_APPLICATION || it.type == AccessibilityWindowInfo.TYPE_SYSTEM
        }.sortedByDescending { it.layer }.take(MAX_LISTED_WINDOWS).mapNotNull { window ->
            checkActive()
            val bounds = Rect().also(window::getBoundsInScreen)
            if (!bounds.intersect(screenBounds)) return@mapNotNull null
            val root = window.root ?: return@mapNotNull WorkflowPageWindow(window, "未知应用", "", "", bounds, false)
            try {
                val owner = root.packageName.optionalText() ?: return@mapNotNull null
                if (root.windowId != window.id) return@mapNotNull null
                val title = window.title.optionalText(128).takeUnless { root.hasProtectedText() }.orEmpty()
                val rootRole = root.hasWorkflowPopupRole()
                val compactWindow = !rootRole && owner == packageName && window.type == AccessibilityWindowInfo.TYPE_APPLICATION &&
                    window.isActive && window.isFocused && window.id != expectedPageWindowId &&
                    bounds.width() >= screen.width / 4 && bounds.height() in (screen.height / 12)..(screen.height * 3 / 5) &&
                    bounds.workflowArea() <= screenBounds.workflowArea() * 3 / 5
                // 部分厂商只报告最上层的独立对话框，根节点仍可能是普通布局。
                val modalPanel = if (compactWindow) findWorkflowPopupScope(root, bounds, checkActive) else null
                val titleAnchored = compactWindow && modalPanel == null && title.isNotBlank()
                WorkflowPageWindow(window, owner, title, root.workflowSurfaceKey(displayId), bounds,
                    rootRole || modalPanel != null || titleAnchored, titleAnchored, modalPanel?.second == false)
            } finally {
                root.recycle()
            }
        }.toList()
        val active = entries.firstOrNull { it.isFocused && (it.window.type == AccessibilityWindowInfo.TYPE_APPLICATION ||
            it.bounds.width() >= screen.width / 4 && it.bounds.height() >= screen.height / 10) }
        fun state(page: JSONObject?, popup: WorkflowPopup?, pageWindowId: Int? = null) =
            WorkflowPopupState(active?.takeIf { it.rootKey.isNotEmpty() }?.packageName, page, popup, pageWindowId,
                active?.window?.id, active?.let { displayId })
        val owned = entries.filter { it.window.type == AccessibilityWindowInfo.TYPE_APPLICATION && it.packageName == packageName &&
            it.rootKey.isNotEmpty() }
        val page = owned.firstOrNull { it.window.id == expectedPageWindowId && !it.modalRoot }
            ?: owned.filterNot { it.modalRoot }.maxWithOrNull(compareBy<WorkflowPageWindow> { it.bounds.workflowArea() }
                .thenByDescending { it.window.layer })
        val manualRules = rules.filter { it.popupAnchor != null }
        if (active != null && active in owned && manualRules.isNotEmpty()) {
            val popup = recognizeWorkflowPopup(active, displayId, manualRules, checkActive)
            if (popup != null) {
                // 同一窗口里的弹层或全屏遮挡期间，不能把弹层所在窗口作为原页面。
                val background = page?.takeIf { it.window.id != active.window.id }
                return@withListedWindows state(background?.let { readWorkflowPage(it, displayId, checkActive) }, popup,
                    background?.window?.id)
            }
        }
        val overlay = if (page == null) owned.firstOrNull { it.modalRoot && it.isFocused } else entries.firstOrNull {
            if (!it.isFocused || it.window.layer <= page.window.layer) return@firstOrNull false
            val overlap = Rect(it.bounds)
            overlap.intersect(page.bounds) && overlap.width() >= page.bounds.width() / 4 &&
                overlap.height() >= page.bounds.height() / 10 && (it.packageName != packageName || it.modalRoot ||
                    overlap.workflowArea() < page.bounds.workflowArea() * 9 / 10)
        }
        val selected = overlay ?: active?.takeIf { it in owned && !it.modalRoot } ?: page
            ?: return@withListedWindows state(null, null)
        val currentPageWindow = if (overlay == null) selected.window.id else page?.window?.id
        val backgroundPage = if (overlay != null && page != null) readWorkflowPage(page, displayId, checkActive) else null
        // 窗口切换时根节点可能暂不可读，此时交给桌面只读等待稳定的前景快照。
        val root = selected.window.root ?: return@withListedWindows state(backgroundPage, null, currentPageWindow)
        try {
            if (root.windowId != selected.window.id || root.packageName?.toString() != selected.packageName) {
                return@withListedWindows state(backgroundPage, null, currentPageWindow)
            }
            val selectedScope = if (overlay != null) emptyList<Int>() to true
                else findWorkflowPopupScope(root, selected.bounds, checkActive)
            val pageInfo = if (overlay == null) readWorkflowPage(selected, displayId, checkActive, root, selectedScope?.first)
                else backgroundPage
            val popup = selectedScope?.let { (path, uniqueScope) ->
                withNodePath(root, path, checkActive) { scope ->
                    val safeScope = uniqueScope && !selected.ambiguousModal && selected.packageName == packageName && selected.isFocused &&
                        (overlay == null || scope.hasWorkflowPopupRole() || selected.bounds.workflowArea() <
                            (page?.bounds ?: screenBounds).workflowArea() * 9 / 10)
                    val titleAnchor = selected.title.takeIf { selected.titleAnchored }
                    val match = if (safeScope) findWorkflowPopupMatch(root, scope, selected.bounds, rules, checkActive, titleAnchor) else null
                    val (key, title) = describeWorkflowPopup(scope, displayId, selected.title, checkActive)
                    WorkflowPopup(key, selected.packageName,
                        title.ifEmpty { if (selected.packageName == packageName) "应用弹窗" else "系统或其他应用弹窗" },
                        selected.title, selected.window.id, displayId, path, match, titleAnchor)
                }
            }
            state(pageInfo, popup, currentPageWindow)
        } finally {
            root.recycle()
        }
    }

    private data class WorkflowPopupMarker(val path: List<Int>, val bounds: Rect, val label: String?)

    private fun recognizeWorkflowPopup(
        active: WorkflowPageWindow, displayId: Int, rules: List<WorkflowPopupRule>, checkActive: () -> Unit,
    ): WorkflowPopup? {
        val root = active.window.root ?: return null
        try {
            if (root.windowId != active.window.id || root.packageName?.toString() != active.packageName) return null
            val withinBudget = workflowPopupBudget(checkActive)
            var recognized: WorkflowPopup? = null
            for (rule in rules) {
                val anchor = rule.popupAnchor ?: continue
                val title = findWorkflowPopupMarker(root, rule.popup, active.bounds, withinBudget, checkActive) ?: continue
                val evidence = findWorkflowPopupMarker(root, anchor, active.bounds, withinBudget, checkActive) ?: continue
                val pathLimit = minOf(title.path.size, evidence.path.size)
                val sharedDepth = (0 until pathLimit).firstOrNull { title.path[it] != evidence.path[it] } ?: pathLimit
                if (sharedDepth == 0 || sharedDepth >= pathLimit) continue
                val path = title.path.take(sharedDepth)
                val popup = withNodePath(root, path, checkActive) { scope ->
                    val bounds = scope.bounds()
                    if (!withinBudget() || !scope.isVisibleToUser || !scope.isWorkflowPopupPanel(active.bounds) ||
                        !bounds.contains(title.bounds) || !bounds.contains(evidence.bounds) ||
                        bounds.workflowArea() >= active.bounds.workflowArea() * 9 / 10) return@withNodePath null
                    val caption = title.label ?: active.title.ifBlank { "应用弹层" }
                    WorkflowPopup(scope.workflowSurfaceKey(displayId, caption, includeBounds = true), active.packageName, caption,
                        active.title, active.window.id, displayId, path, null, manualOnly = true, manualRuleId = rule.id)
                } ?: continue
                if (recognized != null) return recognized.copy(manualRuleId = null)
                recognized = popup
            }
            return recognized
        } finally {
            root.recycle()
        }
    }

    private fun findWorkflowPopupMarker(
        root: AccessibilityNodeInfo, selector: Selector, windowBounds: Rect, withinBudget: () -> Boolean, checkActive: () -> Unit,
    ): WorkflowPopupMarker? {
        if (!withinBudget()) return null
        val packageName = root.packageName?.toString()
        var marker: WorkflowPopupMarker? = null
        var matches = 0
        fun inspect(node: AccessibilityNodeInfo): Boolean {
            if (root.windowId != node.windowId || packageName != node.packageName?.toString() || !node.isVisibleToUser ||
                node.hasProtectedText() || !selector.matches(node)) return true
            val bounds = node.bounds()
            if (bounds.isEmpty || !windowBounds.contains(bounds)) return true
            if (++matches != 1) return false
            val path = pathFromRelatedScope(root, node, checkActive) ?: return false
            marker = WorkflowPopupMarker(path, bounds, node.text.optionalText(128) ?: node.contentDescription.optionalText(128))
            return true
        }

        val resourceId = selector.resourceId?.takeIf { ":id/" in it }
        if (resourceId == null) {
            val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, requireReadable = true) { node, _, _ ->
                inspect(node)
            }
            return marker.takeIf { complete && withinBudget() }
        }
        // 精确资源 ID 仅在活动窗口中查询，避免每次观察都遍历行情列表。
        fun inspectCandidates(candidates: List<AccessibilityNodeInfo>): Boolean {
            try {
                return candidates.size <= MAX_CLICK_NODES && candidates.all { node ->
                    withinBudget() && (node == root || inspect(node))
                }
            } finally {
                candidates.forEach { if (it !== root) it.recycle() }
            }
        }
        if (!inspect(root) || !inspectCandidates(root.findAccessibilityNodeInfosByViewId(resourceId))) return null
        if (matches == 0) {
            val text = selector.text ?: selector.contentDescription ?: return null
            if (!withinBudget() || !inspectCandidates(root.findAccessibilityNodeInfosByText(text))) return null
        }
        return marker.takeIf { withinBudget() }
    }

    private fun readWorkflowPage(
        page: WorkflowPageWindow, displayId: Int, checkActive: () -> Unit,
        knownRoot: AccessibilityNodeInfo? = null, excludedPopup: List<Int>? = null,
    ): JSONObject? {
        val root = knownRoot ?: page.window.root ?: return null
        try {
            if (root.windowId != page.window.id || root.packageName?.toString() != page.packageName ||
                root.workflowSurfaceKey(displayId) != page.rootKey) return null
            val structure = workflowPageStructure(root, excludedPopup, checkActive)
            val key = if (structure == null) page.rootKey else "${page.rootKey}:$structure"
            return JSONObject().put("packageName", page.packageName).put("windowId", page.window.id)
                .put("displayId", displayId).put("key", key).put("hasStructure", structure != null)
                .put("structureKey", structure ?: JSONObject.NULL)
        } finally {
            if (knownRoot == null) root.recycle()
        }
    }

    private fun workflowPageStructure(
        root: AccessibilityNodeInfo, excludedPopup: List<Int>?, checkActive: () -> Unit,
    ): String? {
        val deadline = SystemClock.elapsedRealtime() + WORKFLOW_PAGE_STRUCTURE_MS
        val tokens = LinkedHashSet<String>()
        val appClassPrefix = root.packageName?.toString()?.plus(".")
        var remaining = MAX_WORKFLOW_PAGE_NODES
        var hasPageIdentity = false

        fun collect(node: AccessibilityNodeInfo, depth: Int, followsPopupPath: Boolean): Boolean {
            checkActive()
            if (SystemClock.elapsedRealtime() >= deadline) return false
            remaining--
            if (depth != 0 && (!node.isVisibleToUser || node.hasWorkflowPopupRole())) return true

            val className = node.className.optionalText()
            val resourceId = node.viewIdResourceName.optionalText()?.takeUnless { it in WORKFLOW_PAGE_CHROME_IDS }
            val pane = if (Build.VERSION.SDK_INT >= 28 && !node.hasProtectedText()) node.paneTitle.optionalText(128) else null
            if (pane != null || depth > 0 && (resourceId != null ||
                appClassPrefix != null && className?.startsWith(appClassPrefix) == true)) hasPageIdentity = true
            tokens.add(JSONArray().put(depth).put(className).put(resourceId).put(pane).toString())

            // 采集页面布局，跳过行情、会话列表和网页正文等滚动集合中的动态条目。
            if (depth >= MAX_WORKFLOW_PAGE_DEPTH || node.collectionInfo != null ||
                className?.substringAfterLast('.') in WORKFLOW_PAGE_COLLECTIONS) return true

            for (slot in 0 until minOf(node.childCount, MAX_WORKFLOW_PAGE_CHILDREN)) {
                if (remaining == 0) break
                val followsExcluded = followsPopupPath && excludedPopup?.getOrNull(depth) == slot
                if (followsExcluded && excludedPopup.size == depth + 1) continue
                val child = node.getChild(slot) ?: return false
                try {
                    if (!collect(child, depth + 1, followsExcluded)) return false
                } finally {
                    child.recycle()
                }
            }
            return true
        }

        if (!collect(root, 0, excludedPopup != null) || !hasPageIdentity) return null
        return UUID.nameUUIDFromBytes(JSONArray(tokens).toString().toByteArray(Charsets.UTF_8)).toString()
    }

    private fun findWorkflowPopupScope(
        root: AccessibilityNodeInfo, windowBounds: Rect, checkActive: () -> Unit,
    ): Pair<List<Int>, Boolean>? {
        val withinBudget = workflowPopupBudget(checkActive)
        var scopePath: List<Int>? = null
        val complete = visitNodes(root, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, requireReadable = true) { node, _, _ ->
            if (node == root || !node.isVisibleToUser) return@visitNodes true
            val path = when {
                node.hasWorkflowPopupRole() && node.isWorkflowPopupPanel(windowBounds) -> pathFromRelatedScope(root, node, checkActive)
                node.workflowResourceName() in POPUP_TITLE_IDS -> workflowTitlePanelPath(root, node, windowBounds, checkActive)
                else -> null
            }
            if (path != null) {
                val existing = scopePath
                if (existing == null) scopePath = path
                else if (path.size < existing.size || path.subList(0, existing.size) != existing) {
                    return@visitNodes false
                }
            }
            true
        }
        return scopePath?.let { it to complete }
    }

    private fun workflowTitlePanelPath(
        root: AccessibilityNodeInfo, title: AccessibilityNodeInfo, windowBounds: Rect, checkActive: () -> Unit,
    ): List<Int>? {
        val parent = title.parent ?: return null
        try {
            if (parent.workflowResourceName() !in POPUP_TITLE_PANEL_IDS) return null
            val panel = parent.parent ?: return null
            try {
                if (panel == root || panel.childCount < 2 || !panel.isWorkflowPopupPanel(windowBounds) ||
                    panel.bounds().workflowArea() >= windowBounds.workflowArea() * 9 / 10) return null
                return pathFromRelatedScope(root, panel, checkActive)
            } finally {
                panel.recycle()
            }
        } finally {
            parent.recycle()
        }
    }

    private fun AccessibilityNodeInfo.isWorkflowPopupPanel(windowBounds: Rect): Boolean {
        val bounds = bounds()
        return bounds.width() >= windowBounds.width() / 4 && bounds.height() >= windowBounds.height() / 14 &&
            Rect.intersects(bounds, windowBounds)
    }

    private fun findWorkflowPopupMatch(
        root: AccessibilityNodeInfo, scope: AccessibilityNodeInfo, windowBounds: Rect,
        rules: List<WorkflowPopupRule>, checkActive: () -> Unit, titleAnchor: String? = null,
    ): WorkflowPopupMatch? {
        val eligible = rules.filter {
            it.dismiss != null && (titleAnchor == null || it.popup.text == titleAnchor || it.popup.contentDescription == titleAnchor)
        }
        if (eligible.isEmpty() || scope != root && !scope.isVisibleToUser || scope.hasProtectedText()) return null
        val bounds = scope.bounds()
        if (!bounds.intersect(windowBounds)) return null
        val popupCounts = IntArray(eligible.size)
        val identityNodes = IntArray(eligible.size)
        val dismissCounts = IntArray(eligible.size)
        val controls = arrayOfNulls<AccessibilityNodeInfo>(eligible.size)
        val withinBudget = workflowPopupBudget(checkActive)
        try {
            val complete = visitNodes(scope, MAX_CLICK_NODES, MAX_POINT_DEPTH, withinBudget, requireReadable = true) { node, _, _ ->
                if (node.isVisibleToUser && node.packageName?.toString() == root.packageName?.toString() && !node.hasProtectedText() &&
                    Rect.intersects(bounds, node.bounds())) {
                    eligible.forEachIndexed { index, rule ->
                        if (rule.popup.matches(node) && ++popupCounts[index] == 1) identityNodes[index] = node.hashCode()
                        if (rule.dismiss?.matches(node) == true && ++dismissCounts[index] == 1 && node != scope &&
                            bounds.contains(node.bounds()) && node.supportsClick() && !node.isEditable && !node.supportsSetText()) {
                            controls[index] = AccessibilityNodeInfo.obtain(node)
                        }
                    }
                }
                true
            }
            if (!complete) return null
            // 两条规则同时命中时，即使其中只有一条能找到按钮，也需要人工确认。
            val selected = popupCounts.indices.singleOrNull {
                val selector = eligible[it].popup
                popupCounts[it] > 0 || titleAnchor != null && selector.text == titleAnchor && selector.resourceId == null &&
                    selector.contentDescription == null && selector.className == null
            } ?: return null
            if (popupCounts[selected] > 1 || dismissCounts[selected] != 1) return null
            val control = controls[selected] ?: return null
            if (popupCounts[selected] > 0 && control.hashCode() == identityNodes[selected] || control.bounds().isEmpty ||
                !control.isSafeWorkflowDismissControl(withinBudget)) return null
            val path = pathFromRelatedScope(root, control, checkActive) ?: return null
            return WorkflowPopupMatch(eligible[selected], control.workflowSurfaceKey(Display.DEFAULT_DISPLAY, includeBounds = true), path)
        } finally {
            controls.forEach { it?.recycle() }
        }
    }

    private fun dismissWorkflowPopup(
        popup: WorkflowPopup, rules: List<WorkflowPopupRule>, checkActive: () -> Unit, beforeDispatch: () -> Unit,
    ): JSONObject =
        withWindowRoot(popup.windowId, popup.displayId, foreground = true) { root, displayId ->
            val match = popup.match ?: throw popupNotReady()
            val display = getSystemService(DisplayManager::class.java)?.getDisplay(displayId) ?: throw popupNotReady()
            val screen = display.screenGeometry() ?: throw popupNotReady()
            if (root.packageName?.toString() != popup.packageName) throw popupNotReady()
            withNodePath(root, popup.path, checkActive) { scope ->
                if (!scope.refresh() || describeWorkflowPopup(scope, displayId, popup.windowTitle, checkActive).first != popup.key ||
                    findWorkflowPopupMatch(root, scope, Rect(0, 0, screen.width, screen.height), rules, checkActive, popup.titleAnchor) != match) {
                    throw popupNotReady()
                }
            }
            withNodePath(root, match.path, checkActive) { node ->
                val bounds = node.bounds()
                if (!bounds.intersect(0, 0, screen.width, screen.height)) throw popupNotReady()
                val point = findRelatedForegroundPoint(root, displayId, screen, match.path, bounds, null, checkActive)
                if (!node.refresh() || node.packageName?.toString() != popup.packageName || node.windowId != popup.windowId ||
                    node.workflowSurfaceKey(displayId, includeBounds = true) != match.targetKey || !node.isVisibleToUser || !node.supportsClick() ||
                    match.rule.dismiss?.matches(node) != true || !node.isSafeWorkflowDismissControl(workflowPopupBudget(checkActive)) ||
                    display.screenGeometry() != screen || !isWorkflowPopupForeground(popup, point)) throw popupNotReady()
                checkActive()
                beforeDispatch()
                if (!node.performAction(AccessibilityNodeInfo.ACTION_CLICK)) {
                    throw ElementRequestException("ACTION_REJECTED", "应用未接受关闭弹窗的操作")
                }
                JSONObject().put("performed", true)
            }
        }

    private fun isWorkflowPopupForeground(popup: WorkflowPopup, point: Point): Boolean = withListedWindows { displays ->
        val windows = displays.firstOrNull { it.first == popup.displayId }?.second ?: return@withListedWindows false
        val current = windows.firstOrNull { it.id == popup.windowId && it.isActive } ?: return@withListedWindows false
        if (popup.titleAnchor != null && current.title.optionalText(128) != popup.titleAnchor) return@withListedWindows false
        windows.none { it.layer > current.layer && it.covers(point) }
    }

    private fun describeWorkflowPopup(
        scope: AccessibilityNodeInfo, displayId: Int, windowTitle: String, checkActive: () -> Unit,
    ): Pair<String, String> {
        var title: String? = null
        visitNodes(scope, 64, 12, workflowPopupBudget(checkActive)) { node, _, _ ->
            if (node.isVisibleToUser && !node.hasProtectedText() && node.workflowResourceName() in POPUP_TITLE_IDS) {
                title = node.text.optionalText(128) ?: node.contentDescription.optionalText(128)
            }
            title == null
        }
        val caption = title ?: windowTitle
        return scope.workflowSurfaceKey(displayId, caption, includeBounds = true) to caption
    }

    private fun AccessibilityNodeInfo.hasWorkflowPopupRole(): Boolean =
        className?.toString()?.substringAfterLast('.') in POPUP_CLASSES || workflowResourceName() in POPUP_CONTAINER_IDS

    private fun AccessibilityNodeInfo.isSafeWorkflowDismissControl(withinBudget: () -> Boolean): Boolean {
        if (hasProtectedText() || isEditable || supportsSetText()) return false
        var labelled = false
        val complete = visitNodes(this, 16, 6, withinBudget, requireReadable = true) { node, _, _ ->
            if (node.hasProtectedText()) return@visitNodes false
            val labels = listOfNotNull(node.text?.toString(), node.contentDescription?.toString()).filter { it.isNotBlank() }
            labelled = labelled || labels.isNotEmpty()
            labels.all { it.trim().lowercase() in POPUP_DISMISS_LABELS }
        }
        return complete && (labelled || POPUP_DISMISS_ID.containsMatchIn(workflowResourceName().lowercase()))
    }

    private fun AccessibilityNodeInfo.workflowResourceName() = viewIdResourceName?.substringAfterLast('/').orEmpty()

    private fun AccessibilityNodeInfo.workflowSurfaceKey(displayId: Int, title: String = "", includeBounds: Boolean = false): String {
        val source = JSONArray().put(displayId).put(windowId).put(hashCode()).put(className.optionalText())
            .put(captureUniqueId()).put(viewIdResourceName).put(title)
        if (includeBounds) source.put(bounds().toShortString())
        return UUID.nameUUIDFromBytes(source.toString().toByteArray(Charsets.UTF_8)).toString()
    }

    private fun Rect.workflowArea(): Long = width().toLong() * height()

    private fun workflowPopupBudget(checkActive: () -> Unit): () -> Boolean {
        val deadline = SystemClock.elapsedRealtime() + WORKFLOW_POPUP_SEARCH_MS
        return {
            checkActive()
            SystemClock.elapsedRealtime() < deadline
        }
    }

    private fun popupNotReady() = ElementRequestException("TARGET_NOT_READY", "弹窗或关闭控件已变化，请先核对当前页面")

    private fun visitNodes(
        root: AccessibilityNodeInfo,
        maxNodes: Int,
        maxDepth: Int,
        withinBudget: (() -> Boolean)? = null,
        requireReadable: Boolean = false,
        path: MutableList<Int>? = null,
        visitor: (node: AccessibilityNodeInfo, index: Int, parentIndex: Int) -> Boolean,
    ): Boolean {
        var count = 0
        fun visit(node: AccessibilityNodeInfo, parentIndex: Int, depth: Int): Boolean {
            if (count >= maxNodes || depth > maxDepth || withinBudget?.invoke() == false) return false
            val index = count++
            if (!visitor(node, index, parentIndex)) return false
            for (position in 0 until node.childCount) {
                if (withinBudget?.invoke() == false) return false
                val child = node.getChild(position)
                if (child == null) {
                    if (requireReadable) return false
                    continue
                }
                path?.add(position)
                try {
                    if (!visit(child, index, depth + 1)) return false
                } finally {
                    path?.removeAt(path.lastIndex)
                    child.recycle()
                }
            }
            return true
        }
        return visit(root, -1, 0)
    }

    private data class Selector(
        val resourceId: String?,
        val text: String?,
        val contentDescription: String?,
        val className: String?,
        val bounds: Rect?,
        val inputLabel: String?,
    ) {
        fun matches(node: AccessibilityNodeInfo): Boolean =
            (resourceId == null || resourceId == node.viewIdResourceName) &&
                (text == null || !node.hasProtectedText() && text == node.text?.toString()) &&
                (contentDescription == null || !node.hasProtectedText() && contentDescription == node.contentDescription?.toString()) &&
                (className == null || className == node.className?.toString()) &&
                (bounds == null || bounds == node.bounds()) &&
                (inputLabel == null || inputLabel == node.localInputLabel())

        companion object {
            private val supportedFields = setOf("resourceId", "text", "contentDescription", "className", "bounds", "inputLabel")

            fun parse(selector: JSONObject?): Selector {
                if (selector == null || selector.keys().asSequence().any { it !in supportedFields }) {
                    throw ElementRequestException("INVALID_SELECTOR", "选择器包含无效字段")
                }
                val value = Selector(
                    selector.optionalString("resourceId"),
                    selector.optionalString("text"),
                    selector.optionalString("contentDescription"),
                    selector.optionalString("className"),
                    selector.optionalBounds(),
                    selector.optionalString("inputLabel"),
                )
                if (value.resourceId == null && value.text == null && value.contentDescription == null &&
                    value.className == null && value.bounds == null && value.inputLabel == null
                ) {
                    throw ElementRequestException("INVALID_SELECTOR", "至少提供一个有效定位条件")
                }
                return value
            }
        }
    }

    private companion object {
        const val TAG = "ElementService"
        const val MAX_LISTED_WINDOWS = 96
        const val MAX_CAPTURE_NODES = 8192
        const val MAX_CAPTURE_READS = 16384
        const val MAX_CAPTURE_BYTES = 16 * 1024 * 1024
        const val MAX_CAPTURE_DEPTH = 64
        const val MAX_NODE_PATH = 128
        const val MAX_CAPTURE_PAGES = 192
        const val CAPTURE_PAGE_NODES = 128
        const val CAPTURE_PAGE_READS = 256
        const val CAPTURE_PAGE_BYTES = 512 * 1024 - 1024
        const val CAPTURE_PAGE_MS = 65L
        const val CAPTURE_TIME_MS = 25_000L
        const val CAPTURE_TTL_MS = 30_000L
        const val MAX_DEPTH = 40
        const val MAX_TREE_BYTES = 2 * 1024 * 1024 - 1024
        const val MAX_POINT_READS = 4096
        const val MAX_POINT_DEPTH = 64
        const val MAX_POINT_HITS = 12
        const val MAX_RELATED_POINT_BYTES = 512 * 1024
        const val POINT_SEARCH_MS = 1600L
        const val MAX_WORKFLOW_ANCHOR_NODES = 64
        const val MAX_WORKFLOW_ANCHORS = 3
        const val MAX_WORKFLOW_CANDIDATES = 5
        const val MAX_WORKFLOW_POPUP_RULES = 12
        const val WORKFLOW_POPUP_SEARCH_MS = 500L
        const val WORKFLOW_PAGE_STRUCTURE_MS = 150L
        const val MAX_WORKFLOW_PAGE_NODES = 192
        const val MAX_WORKFLOW_PAGE_DEPTH = 6
        const val MAX_WORKFLOW_PAGE_CHILDREN = 20
        val WORKFLOW_PAGE_CHROME_IDS = setOf("android:id/content", "android:id/statusBarBackground",
            "android:id/navigationBarBackground", "android:id/action_bar_container", "android:id/decor_content_parent")
        val WORKFLOW_PAGE_COLLECTIONS = setOf("AbsListView", "ListView", "GridView", "RecyclerView", "WebView")
        val POPUP_CLASSES = setOf("Dialog", "AlertDialog", "AppCompatDialog", "BottomSheetDialog", "DialogFragment")
        val POPUP_CONTAINER_IDS = setOf("parentPanel", "alertDialogPanel", "dialog_container", "design_bottom_sheet",
            "modal_bottom_sheet", "modalBottomSheet")
        val POPUP_TITLE_IDS = setOf("alertTitle", "alert_title", "dialog_title", "dialogTitle")
        val POPUP_TITLE_PANEL_IDS = setOf("topPanel", "title_template", "titlePanel", "dialog_title_panel")
        val POPUP_DISMISS_LABELS = setOf("关闭", "关闭弹窗", "取消", "稍后", "稍后再说", "暂不", "暂不更新", "暂时不用",
            "不用了", "跳过", "close", "close dialog", "cancel", "dismiss", "not now", "later", "no thanks", "skip", "×")
        val POPUP_DISMISS_ID = Regex("(?:^|[_-])(?:close|cancel|dismiss|skip)(?:$|[_-])")
        const val MAX_CLICK_NODES = 4096
        const val MAX_CLICK_PREVIEWS = 12
        const val MAX_CLICK_ANCHOR_SCOPES = 4
        const val MAX_RELATED_CONDITIONS = 8
        const val MAX_RELATION_DEPTH = 8
        const val MAX_RELATION_COMPARISONS = 1_000_000
        val CONTAINER_RELATIONS = setOf("sameContainer", "above", "below")
        val RELATED_KINDS = setOf("parent", "ancestor", "child", "descendant", "sibling", "previousSibling", "nextSibling") + CONTAINER_RELATIONS
        const val CLICK_SEARCH_MS = 1600L
        const val MAX_NODE_TEXT_LENGTH = 512
        const val MAX_LAUNCHER_APPS = 1024
        const val MAX_LAUNCHER_APPS_BYTES = 512 * 1024
        const val MAX_NODE_ACTIONS = 16
        const val MAX_INPUT_SCOPE_CHILDREN = 6
        const val MAX_ACTION_LABEL_LENGTH = 128
        const val MAX_INPUT_LENGTH = 4096
        const val KEYBOARD_INPUT_TTL_MS = 12_000L
        val KEYBOARD_SUBMISSION_LABELS = setOf("确认", "确定", "完成", "提交", "下单", "买入", "卖出",
            "ok", "done", "confirm", "submit", "place order", "buy", "sell")

        fun CharSequence?.stringValue(): String = this?.takeIf { it.length <= MAX_NODE_TEXT_LENGTH }?.toString().orEmpty()

        fun CharSequence?.optionalText(maxLength: Int = MAX_NODE_TEXT_LENGTH): String? =
            this?.takeIf { it.length in 1..maxLength }?.toString()

        fun AccessibilityNodeInfo.bounds(): Rect = Rect().also { getBoundsInScreen(it) }

        fun AccessibilityNodeInfo.hasProtectedText() =
            isPassword || Build.VERSION.SDK_INT >= 34 && isAccessibilityDataSensitive

        fun AccessibilityNodeInfo.captureUniqueId(): String? =
            if (Build.VERSION.SDK_INT >= 33) uniqueId.optionalText() else null

        fun AccessibilityNodeInfo.supportsSetText() = actionList.any { it.id == AccessibilityNodeInfo.ACTION_SET_TEXT }

        fun AccessibilityNodeInfo.localInputLabel(writable: Boolean = supportsSetText()): String? {
            if (!writable || !isVisibleToUser || !isEnabled || isPassword ||
                Build.VERSION.SDK_INT >= 34 && isAccessibilityDataSensitive) return null
            val container = parent ?: return null
            try {
                val count = container.childCount
                if (!container.isVisibleToUser || !container.isEnabled || container.isScrollable ||
                    container.collectionInfo != null || count !in 2..MAX_INPUT_SCOPE_CHILDREN) return null
                val field = bounds()
                val area = container.bounds()
                val height = field.bottom.toLong() - field.top
                if (field.isEmpty || !area.contains(field) || area.bottom.toLong() - area.top > 4 * height) return null

                // 仅在同一个小容器确认静态标签和唯一输入框，避免借用相邻字段的标签。
                var foundField = false
                var label: String? = null
                for (index in 0 until count) {
                    val child = container.getChild(index) ?: return null
                    try {
                        if (child == this) {
                            foundField = true
                            continue
                        }
                        if (!child.isVisibleToUser || !child.isEnabled) continue
                        val actions = child.actionList
                        if (actions.any { it.id == AccessibilityNodeInfo.ACTION_SET_TEXT }) return null
                        if (child.childCount != 0 || child.isEditable || child.isClickable || child.isLongClickable ||
                            child.isScrollable || child.isCheckable || child.isPassword ||
                            Build.VERSION.SDK_INT >= 34 && child.isAccessibilityDataSensitive ||
                            actions.any { it.id == AccessibilityNodeInfo.ACTION_CLICK || it.id == AccessibilityNodeInfo.ACTION_LONG_CLICK }) continue
                        val title = (child.text.optionalText() ?: child.contentDescription.optionalText())?.trim()
                            ?.takeIf { it.isNotEmpty() } ?: continue
                        val neighbor = child.bounds()
                        if (neighbor.isEmpty || !area.contains(neighbor)) continue
                        val above = neighbor.left < field.right && field.left < neighbor.right &&
                            field.top.toLong() - neighbor.bottom in 0..height
                        val beside = neighbor.top < field.bottom && field.top < neighbor.bottom &&
                            maxOf(neighbor.left.toLong() - field.right, field.left.toLong() - neighbor.right) in 0..height
                        if (!above && !beside) continue
                        if (label != null) return null
                        label = title
                    } finally {
                        child.recycle()
                    }
                }
                return label.takeIf { foundField }
            } finally {
                container.recycle()
            }
        }

        fun Rect.toJson(): JSONObject = JSONObject()
            .put("left", left).put("top", top).put("right", right).put("bottom", bottom)

        fun JSONObject.requiredString(name: String, maximumLength: Int): String {
            val value = opt(name) as? String
            if (value.isNullOrBlank() || value.length > maximumLength) {
                throw ElementRequestException("BAD_REQUEST", "缺少或无效的字段 $name")
            }
            return value
        }

        fun JSONObject.requiredInteger(name: String): Int = opt(name) as? Int
            ?: throw ElementRequestException("BAD_REQUEST", "字段 $name 必须为整数")

        fun JSONObject.optionalIndex(name: String): Int? {
            if (isNull(name)) return null
            return requiredInteger(name).takeIf { it >= 0 }
                ?: throw ElementRequestException("BAD_REQUEST", "字段 $name 必须是非负整数")
        }

        fun JSONObject.optionalPath(name: String): List<Int> {
            if (isNull(name)) return emptyList()
            val path = optJSONArray(name)?.takeIf { it.length() <= MAX_NODE_PATH }
                ?: throw ElementRequestException("BAD_REQUEST", "子树路径无效或超过长度限制")
            return List(path.length()) { index ->
                (path.opt(index) as? Int)?.takeIf { it >= 0 }
                    ?: throw ElementRequestException("BAD_REQUEST", "子树路径必须由非负整数构成")
            }
        }

        fun JSONObject.requiredSnapshotId(): String {
            val id = requiredString("snapshotId", 32)
            if (id.length != 32 || id.any { it !in '0'..'9' && it !in 'a'..'f' }) {
                throw ElementRequestException("BAD_REQUEST", "无效的采集快照 ID")
            }
            return id
        }

        fun JSONObject.optionalBoolean(name: String): Boolean {
            if (isNull(name)) return false
            return opt(name) as? Boolean ?: throw ElementRequestException("BAD_REQUEST", "字段 $name 必须为布尔值")
        }

        fun JSONObject.requiredFraction(name: String): Double {
            val value = (opt(name) as? Number)?.toDouble()
            if (value == null || !value.isFinite() || value < 0.0 || value >= 1.0) {
                throw ElementRequestException("BAD_REQUEST", "$name 必须为大于等于 0 且小于 1 的数值")
            }
            return value
        }

        fun JSONObject.optionalString(name: String): String? {
            if (isNull(name)) return null
            val value = opt(name) as? String
            if (value == null || value.length > MAX_NODE_TEXT_LENGTH) {
                throw ElementRequestException("INVALID_SELECTOR", "无效的定位字段 $name")
            }
            return value.takeIf { it.isNotBlank() }
        }

        fun JSONObject.optionalBounds(): Rect? {
            if (isNull("bounds")) return null
            val value = optJSONObject("bounds")
                ?: throw ElementRequestException("INVALID_SELECTOR", "bounds 必须为坐标对象")
            val left = value.requiredInteger("left")
            val top = value.requiredInteger("top")
            val right = value.requiredInteger("right")
            val bottom = value.requiredInteger("bottom")
            if (left > right || top > bottom) {
                throw ElementRequestException("INVALID_SELECTOR", "坐标范围无效")
            }
            return Rect(left, top, right, bottom)
        }
    }
}
