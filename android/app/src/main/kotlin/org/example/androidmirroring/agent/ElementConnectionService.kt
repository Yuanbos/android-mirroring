package org.example.androidmirroring.agent

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.util.Log

class ElementConnectionService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        requireNotNull(getSystemService(NotificationManager::class.java)).createNotificationChannel(
            NotificationChannel(CHANNEL_ID, getString(R.string.connection_notification_channel), NotificationManager.IMPORTANCE_LOW),
        )
        val activity = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val notification = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_menu_view)
            .setContentTitle(getString(R.string.service_name))
            .setContentText(getString(R.string.connection_notification_text))
            .setContentIntent(activity)
            .setCategory(Notification.CATEGORY_SERVICE)
            .setOnlyAlertOnce(true)
            .setOngoing(true)
            .build()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
        startPending = false
        foreground = true
        // 解绑可能发生在系统派发启动之前。先履行前台启动约定，再结束过期的启动。
        if (!socketConnected) stopSelf(startId)
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        foreground = false
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    companion object {
        private const val CHANNEL_ID = "element_connection"
        private const val NOTIFICATION_ID = 1
        private const val TAG = "ElementConnection"

        // 无障碍服务、前台服务和 Activity 都在同一进程的主线程更新此状态。
        private var socketConnected = false
        private var startPending = false
        private var foreground = false

        internal fun setSocketConnected(context: Context, connected: Boolean) {
            socketConnected = connected
            if (connected) {
                startIfConnected(context)
            } else if (foreground) {
                foreground = false
                context.stopService(Intent(context, ElementConnectionService::class.java))
            }
        }

        internal fun startIfConnected(context: Context) {
            if (!socketConnected || startPending || foreground) return
            try {
                startPending = true
                context.startForegroundService(Intent(context, ElementConnectionService::class.java))
            } catch (error: IllegalStateException) {
                // 系统限制后台启动时，等用户打开同屏元素服务后重试。
                startPending = false
                Log.i(TAG, "等待应用窗口可见后启动元素连接", error)
            } catch (error: SecurityException) {
                startPending = false
                Log.w(TAG, "系统未允许启动元素连接", error)
            }
        }
    }
}
