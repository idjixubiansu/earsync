package dev.earsync.receiver;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.os.Build;
import android.os.IBinder;

public final class ReceiverService extends Service {

    private static final String CHANNEL_ID = "earsync_rx";
    private static final int NOTIF_ID = 1001;
    static final String EXTRA_PORT = "port";
    static final String ACTION_START = "dev.earsync.receiver.START";
    static final String ACTION_STOP = "dev.earsync.receiver.STOP";

    private static ReceiverEngine engine;
    private static final StringBuilder log = new StringBuilder();

    static ReceiverEngine engine() { return engine; }

    static String logText() {
        synchronized (log) { return log.toString(); }
    }

    private static void append(String line) {
        synchronized (log) {
            log.append(line).append('\n');
            if (log.length() > 8000) log.delete(0, log.length() - 6000);
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent != null ? intent.getAction() : ACTION_START;
        if (ACTION_STOP.equals(action)) {
            stopSelf();
            return START_NOT_STICKY;
        }

        int port = intent != null ? intent.getIntExtra(EXTRA_PORT, 5004) : 5004;
        createChannel();
        Notification n = new Notification.Builder(this, CHANNEL_ID)
                .setContentTitle("EarSync 接收中")
                .setContentText("UDP 端口 " + port)
                .setSmallIcon(android.R.drawable.ic_media_play)
                .setOngoing(true)
                .build();

        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(NOTIF_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);
        } else {
            startForeground(NOTIF_ID, n);
        }

        if (engine == null) {
            append("启动，端口 " + port);
            engine = new ReceiverEngine(port, ReceiverService::append);
            engine.start();
        }
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        if (engine != null) {
            engine.stop();
            engine = null;
        }
        append("服务结束");
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) { return null; }

    private void createChannel() {
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "接收服务", NotificationManager.IMPORTANCE_LOW);
        ch.setDescription("EarSync 后台接收 PC 音频");
        nm.createNotificationChannel(ch);
    }
}
