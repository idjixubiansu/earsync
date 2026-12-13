package dev.earsync.receiver;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

public final class MainActivity extends Activity {

    private EditText portInput;
    private TextView status;
    private TextView logView;
    private boolean running;
    private boolean pendingSelfTest;
    private TextView stView;
    private final Handler handler = new Handler(Looper.getMainLooper());

    private final Runnable ticker = new Runnable() {
        @Override public void run() {
            ReceiverEngine e = ReceiverService.engine();
            if (e != null && running) {
                status.setText(String.format(
                        "pkt/s=%d  缓冲=%d帧  丢=%d  欠载=%d  单程延迟=%dms（最小 %dms）",
                        e.packetsPerSec, e.bufferedFrames, e.lostTotal, e.underruns,
                        e.delayNow, e.delayMin));
            }
            logView.setText(ReceiverService.logText());
            handler.postDelayed(this, 500);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (16 * getResources().getDisplayMetrics().density);
        root.setPadding(pad, pad, pad, pad);

        TextView title = new TextView(this);
        title.setText("EarSync 接收端（M1 明文 PCM）");
        title.setTextSize(20);
        root.addView(title);

        portInput = new EditText(this);
        portInput.setInputType(InputType.TYPE_CLASS_NUMBER);
        portInput.setText("5004");
        portInput.setHint("UDP 端口");
        root.addView(portInput, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        Button toggle = new Button(this);
        toggle.setText("开始接收");
        toggle.setOnClickListener(v -> {
            if (!running) {
                startReceiver();
                toggle.setText("停止");
            } else {
                stopReceiver();
                toggle.setText("开始接收");
            }
        });
        root.addView(toggle);

        Button selfTest = new Button(this);
        selfTest.setText("延迟自测（戴好耳机，约 8 秒）");
        selfTest.setOnClickListener(v -> runSelfTest());
        root.addView(selfTest);

        Button doubleTest = new Button(this);
        doubleTest.setText("双声自测（电脑外放+耳机，8 秒）");
        doubleTest.setOnClickListener(v -> runDoubleTest());
        root.addView(doubleTest);

        stView = new TextView(this);
        stView.setTextSize(13);
        stView.setText("自测结果会显示在这里");
        root.addView(stView);

        status = new TextView(this);
        status.setText("未启动");
        status.setTextSize(14);
        root.addView(status);

        logView = new TextView(this);
        logView.setTextSize(12);
        ScrollView scroll = new ScrollView(this);
        scroll.addView(logView);
        root.addView(scroll, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        setContentView(root);

        // 允许 adb 直接拉起接收端：am start -n dev.earsync.receiver/.MainActivity --ez start true
        if (getIntent() != null && getIntent().getBooleanExtra("start", false)) {
            startReceiver();
            toggle.setText("停止");
        }

        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, 1);
        }
    }

    private void startReceiver() {
        int port;
        try {
            port = Integer.parseInt(portInput.getText().toString().trim());
        } catch (NumberFormatException ex) {
            port = 5004;
        }
        Intent i = new Intent(this, ReceiverService.class)
                .setAction(ReceiverService.ACTION_START)
                .putExtra(ReceiverService.EXTRA_PORT, port);
        startForegroundService(i);
        running = true;
        handler.post(ticker);
    }

    private void stopReceiver() {
        stopService(new Intent(this, ReceiverService.class));
        running = false;
        status.setText("已停止");
    }

    @Override
    protected void onDestroy() {
        handler.removeCallbacks(ticker);
        super.onDestroy();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == 3) {
            if (grantResults.length > 0 && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
                runDoubleTest();
            } else {
                stView.setText("没有麦克风权限，无法双声自测");
            }
            return;
        }
        if (requestCode == 2) {
            if (grantResults.length > 0 && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
                runSelfTest();
            } else {
                stView.setText("没有麦克风权限，无法自测");
            }
        }
    }

    private void runDoubleTest() {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO}, 3);
            return;
        }
        stView.setText("录音 8 秒… 电脑那边正同时外放和推流，别出声");
        SelfTest.runDouble(this, text -> runOnUiThread(() -> stView.setText(text)));
    }

    private void runSelfTest() {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            pendingSelfTest = true;
            requestPermissions(new String[]{Manifest.permission.RECORD_AUDIO}, 2);
            return;
        }
        pendingSelfTest = false;
        stView.setText("测量中… 耳机戴好、别出声（约 8 秒）");
        SelfTest.run(this, text -> runOnUiThread(() -> stView.setText(text)));
    }
}
