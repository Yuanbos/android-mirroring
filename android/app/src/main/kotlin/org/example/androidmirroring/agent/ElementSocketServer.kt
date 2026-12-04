package org.example.androidmirroring.agent

import android.net.LocalServerSocket
import android.net.LocalSocket
import android.os.Handler
import android.os.SystemClock
import android.util.Log
import org.json.JSONException
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.IOException
import java.nio.ByteBuffer
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutionException
import java.util.concurrent.FutureTask
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import java.util.concurrent.atomic.AtomicBoolean

internal class ElementRequestException(val code: String, message: String) : Exception("[$code] $message")

internal class ElementSocketServer(
    private val mainHandler: Handler,
    private val handleRequest: (String, JSONObject, () -> Unit) -> JSONObject,
    private val onStopped: (ElementSocketServer) -> Unit,
) : Closeable {
    private val listener = LocalServerSocket(SOCKET_NAME)
    private val stopped = AtomicBoolean()
    private val clients = ConcurrentHashMap.newKeySet<LocalSocket>()
    private val workers = ThreadPoolExecutor(
        0, 2, 30, TimeUnit.SECONDS, SynchronousQueue(),
        { task -> Thread(task, "element-socket-client") },
    )

    fun start() {
        Thread(::acceptConnections, "element-socket-listener").start()
    }

    private fun acceptConnections() {
        try {
            while (!stopped.get()) {
                val client = listener.accept()
                clients.add(client)

                // 只信任操作系统提供的对端身份，套接字名称不作为凭据。
                val allowed = runCatching { client.peerCredentials.uid == ADB_SHELL_UID }.getOrDefault(false)
                if (!allowed || stopped.get()) {
                    closeClient(client)
                    continue
                }

                try {
                    workers.execute { serveClient(client) }
                } catch (_: RejectedExecutionException) {
                    closeClient(client)
                }
            }
        } catch (error: IOException) {
            if (!stopped.get()) Log.w(TAG, "元素服务套接字停止接收连接", error)
        } finally {
            close()
        }
    }

    private fun serveClient(client: LocalSocket) {
        try {
            client.soTimeout = IDLE_TIMEOUT_MS
            val input = client.inputStream.buffered()
            val output = client.outputStream.buffered()
            while (!stopped.get()) {
                val request = try {
                    readRequest(input) ?: break
                } catch (error: ElementRequestException) {
                    output.write(response("", error = error.message).toString().toByteArray(Charsets.UTF_8))
                    output.write('\n'.code)
                    output.flush()
                    break
                }
                output.write(processRequest(request).toString().toByteArray(Charsets.UTF_8))
                output.write('\n'.code)
                output.flush()
            }
        } catch (_: IOException) {
            // 客户端断开或读取超时后，当前连接即可释放。
        } finally {
            closeClient(client)
        }
    }

    private fun readRequest(input: BufferedInputStream): String? {
        val bytes = ByteArrayOutputStream()
        while (true) {
            when (val value = input.read()) {
                -1 -> return null
                '\n'.code -> return Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes.toByteArray())).toString()
                else -> {
                    if (bytes.size() >= MAX_REQUEST_BYTES) {
                        throw ElementRequestException("REQUEST_TOO_LARGE", "请求超过 64 KiB")
                    }
                    bytes.write(value)
                }
            }
        }
    }

    private fun processRequest(line: String): JSONObject {
        val request = try {
            JSONObject(line)
        } catch (_: JSONException) {
            return response("", error = "[BAD_REQUEST] 请求必须是 JSON 对象")
        }
        val requestId = request.opt("requestId") as? String
        if (requestId.isNullOrBlank() || requestId.length > 128) {
            return response("", error = "[BAD_REQUEST] requestId 必须是 1 至 128 字符的字符串")
        }
        val operation = request.opt("operation") as? String
        if (operation.isNullOrBlank()) {
            return response(requestId, error = "[BAD_REQUEST] 缺少操作名称")
        }
        if (stopped.get()) return response(requestId, error = "[SERVICE_UNAVAILABLE] 元素服务已停止")
        // 连接探测无需访问无障碍节点，避免被前台窗口正在执行的扫描阻塞。
        if (operation == "ping") {
            return response(requestId, result = JSONObject().put("protocolVersion", 2).put("supportsClickResolution", true)
                .put("supportsLocatorCandidatePreview", true)
                .put("supportsWorkflowCandidateResolution", true).put("supportsRelatedLocators", true)
                .put("supportsKeyboardDismissal", true).put("supportsTargetReadiness", true)
                .put("supportsWorkflowPopups", true).put("supportsWorkflowPopupRecognition", true))
        }

        val deadline = SystemClock.elapsedRealtime() + REQUEST_TIMEOUT_MS
        val checkActive = {
            if (stopped.get()) throw ElementRequestException("SERVICE_UNAVAILABLE", "元素服务已停止")
            if (SystemClock.elapsedRealtime() >= deadline) {
                throw ElementRequestException("TIMEOUT", "等待元素服务超时，请先核实动作结果")
            }
        }
        // 无障碍节点只在服务主线程访问，IO 线程负责等待及写响应。
        val task = FutureTask {
            checkActive()
            handleRequest(operation, request, checkActive)
        }
        if (!mainHandler.post(task)) {
            return response(requestId, error = "[SERVICE_UNAVAILABLE] 无法访问元素服务")
        }
        return try {
            response(requestId, result = task.get(REQUEST_TIMEOUT_MS, TimeUnit.MILLISECONDS))
        } catch (_: TimeoutException) {
            response(requestId, error = "[TIMEOUT] 等待元素服务超时，请先核实动作结果")
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            response(requestId, error = "[SERVICE_UNAVAILABLE] 元素服务已停止")
        } catch (error: ExecutionException) {
            val cause = error.cause
            if (cause is ElementRequestException) {
                response(requestId, error = cause.message)
            } else {
                Log.w(TAG, "处理元素请求失败", cause)
                response(requestId, error = "[INTERNAL_ERROR] 处理元素请求失败")
            }
        } finally {
            task.cancel(false)
            mainHandler.removeCallbacks(task)
        }
    }

    private fun response(requestId: String, result: JSONObject? = null, error: String? = null): JSONObject =
        JSONObject()
            .put("requestId", requestId)
            .put("ok", error == null)
            .put("result", result ?: JSONObject.NULL)
            .put("error", error ?: JSONObject.NULL)

    private fun closeClient(client: LocalSocket) {
        clients.remove(client)
        runCatching { client.close() }
    }

    override fun close() {
        if (!stopped.compareAndSet(false, true)) return
        runCatching { listener.close() }
        clients.forEach(::closeClient)
        workers.shutdownNow()
        mainHandler.post { onStopped(this) }
    }

    private companion object {
        const val TAG = "ElementSocketServer"
        const val SOCKET_NAME = "androidmirroring.elements"
        const val ADB_SHELL_UID = 2000
        const val MAX_REQUEST_BYTES = 64 * 1024
        const val IDLE_TIMEOUT_MS = 10_000
        const val REQUEST_TIMEOUT_MS = 4_000L
    }
}
