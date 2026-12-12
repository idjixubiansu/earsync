# AudioBridge 技术设计文档

> 电脑音频 → 局域网 → 手机系统混音 → 单一蓝牙耳机输出
> 版本 v1.0 ｜ 2026-12-12 ｜ 基于 v0.2 设计稿核验后重写

---

## 0. 结论摘要（先看这 30 行）

**可行性：成立。** 核心原理没有问题——Android 的 AudioFlinger 会把所有 `USAGE_MEDIA` 播放流混音后统一送往当前音频路由（这里是 A2DP 蓝牙），所以"一个普通媒体 App + 手机本地音乐 → 同一只耳机"在系统层面是天然成立的，不需要 root、不需要系统权限。

**但有三件事必须先确认，否则整个项目可能白做：**

| # | 必须先确认 | 为什么致命 | 不成立怎么办 |
|---|---|---|---|
| P1 | 你的耳机**真的不支持多点连接**（Multipoint） | 2020 年后的中高端耳机多数支持同时连 2 台设备（PC + 手机），连上就自动混音。这个项目就是"用软件复刻多点连接" | 先花 5 分钟在耳机 App 里找 Multipoint/双设备开关；支持就不用做这个项目了 |
| P2 | 你要求的"延迟 ≤150ms"用在什么场景 | 蓝牙 A2DP 本身就有 **150–250ms** 固定延迟（不改协议无法消除）。如果目的是**看视频/打游戏**，PC 画面和耳机声音会差 0.25–0.4 秒，音画不同步，这是设计无法解决的 | 只用于听音乐/播客 → 完全没问题；要音画同步 → 得换方案（见 §2.3） |
| P3 | 手机是哪台、Android 版本 | AAudio 需 API 26+；Android 12+ 才稳定；BT 编解码能力因厂商差异大 | 见 §12 兼容性矩阵 |

**v0.2 设计的 4 处硬错误（必须改）：**

1. **`.NET 8` 已经死了。** .NET 8 LTS 支持已于 **2026-11-10** 结束（今天 2026-12-12），新项目不应基于它。→ 改用 **.NET 10 LTS**（2025-11-11 发布，支持到 2028-11-14）。
2. **`libsodium` 并没有公开的 SPAKE2+ API。** 官方路线图标注 SPAKE2+ 为 DONE，但**并未进入 libsodium 公开发布的 API**；`crypto_spake_*` 来自独立项目 `spake2-ee`（需自行编译，且 API 面向"口令 + Argon2id 存储体"，不适合本场景）。而且——**本场景根本不需要 PAKE**（理由见 §8.1）。
3. **`EncryptedSharedPreferences` 已被官方废弃**（`androidx.security:security-crypto` 整库 deprecated，无 drop-in 替代）。→ 改用 Keystore + DataStore。
4. **延迟预算自相矛盾。** 文档一边写"链路 ≤150ms"，一边列出 100–170ms 的预算，且把 AAudio 低延迟路径（10–40ms）算进去——但**音频输出路由到蓝牙时，根本走不了 AAudio 的 fast/MMAP 通道**，缓冲大小由 Bluetooth HAL 决定。真实值见 §6。

**6 处该简化的地方（改动后代码量少一半以上）：**

| # | v0.2 做法 | 建议 | 理由 |
|---|---|---|---|
| S1 | SPAKE2+ + Noise XX 两层握手 | MVP：**QR 直接携带 32 字节随机 PSK + AES-256-GCM**；需要时再演进到 Noise NKpsk2 | PSK 是 256 位随机量，PAKE 保护的"低熵口令字典攻击"问题不存在；两层握手只是把 bug 面翻倍 |
| S2 | Windows 端 P/Invoke libsodium | **零原生依赖**：.NET 自带 `AesGcm`、`HKDF`、`RandomNumberGenerator` | 少一个 DLL、少一套分发/签名问题 |
| S3 | NSD（mDNS）自动发现 | MVP：**QR 里直接写 PC 的 `IP:端口`** | 省掉 MulticastLock、Android 12+ 解析失败、企业网络禁组播等一整类坑 |
| S4 | AAudio/Oboe（C++/NDK） | MVP：**Java `AudioTrack`**（API 26+ 的 `Builder` + `PERFORMANCE_MODE_LOW_LATENCY`） | 输出是蓝牙，低延迟路径本来就够不着；上 NDK 只增加构建复杂度 |
| S5 | libopus JNI（Android） | MVP：**Concentus Java 版**（与 C# 版同源，纯 Java，零 JNI）；确有性能瓶颈再换 libopus | 解码一条 20ms 立体声帧的开销在手机上是零头 |
| S6 | 一上来就 Opus | **M1 用裸 PCM（48kHz/16bit/立体声）先验证整条链路** | 码率 1.5Mbps，5GHz Wi-Fi 毫无压力；先证明"能出声、延迟多少"，再谈编码 |

**一句话结论：** 把安全层降到"PSK+AES-GCM"、把发现层降到"QR 带 IP"、把播放层降到"AudioTrack"、把编解码推迟到 M2、把框架换成 .NET 10——这个项目从"两个月做不完"变成"两三周能跑通"。

---

## 1. 需求与边界

### 1.1 场景

用户的蓝牙耳机**同时只能连一台设备**（这一点是项目成立的唯一前提）。日常痛点是：耳机连着手机听音乐，电脑上的声音（会议、视频、音乐）就听不到；想切到电脑就得断开手机。

AudioBridge 的做法：PC 端采集系统音频 → 局域网低延迟传输 → 手机端作为一个普通媒体 App 播放 → **AudioFlinger 把 PC 音频和手机本地音频混音** → 一并从同一只耳机输出。

### 1.2 我在原需求上补的"隐藏需求"

这些 v0.2 没写，但不做就会被用户骂：

- **不能打断手机正在播的音乐。** 一旦 App 申请 AudioFocus，系统会把其他音乐 App 暂停/压低——那就不是"混音"了。→ 明确：**全程不申请音频焦点**（见 §11.1）。
- **长时间不断流。** 蓝牙 A2DP 在无音频约 1–2 秒后会进入低功耗/挂起，恢复要 300ms+ 且伴随"咔哒"声。→ 必须**持续发送静音帧**，而非"没声音就不发"。
- **时钟漂移。** PC 声卡和手机晶振有 PPM 级偏差，一小时就能累积几十毫秒。→ ASRC 微调 ±0.5%。
- **断线要自己恢复。** Wi-Fi 漫游、屏幕熄灭、PC 休眠，都要能自动重连并让用户看得懂状态。
- **PC 防火墙。** Windows Defender 默认拦入站 UDP。→ 首次运行必须能自动加防火墙规则或给出明确指引（见 §12.1）。

### 1.3 明确非目标

- ❌ 音画同步（蓝牙固有延迟，无解；见 §2.3）
- ❌ 公网传输（只做同局域网；不做 NAT 穿透）
- ❌ iOS（AudioUnit 侧可行，但用户用 Android）
- ❌ 手机 → PC 反向控制
- ❌ 账号 / 云端 / 跨设备同步
- ❌ 进程级采集（只采全系统混音；进程级需 Win10 build 20348+ 的 `ActivateAudioInterfaceAsync`，列为远期）

---

## 2. 可行性判断（原理层面）

### 2.1 混音路径为什么会成立

Android 的音频输出链路是：

```
App 播放流 (USAGE_MEDIA) ─┐
系统提示音 ───────────────┤
其他 App 播放流 ──────────┼──► AudioFlinger 混音器 ──► Audio HAL ──► A2DP 编码 ──► 蓝牙耳机
本地媒体 App（音乐）──────┘
```

A2DP 是**单一输出设备**，系统中所有播放流最终都在这一个 sink 上混音。所以只要我们的 App 以"普通媒体应用"身份播放，就不需要任何特殊能力，系统会自动完成混音。**这一条是整个方案的地基，v0.2 判断正确。**

关键细节：必须使用 `AudioAttributes.USAGE_MEDIA + CONTENT_TYPE_MUSIC`，否则某些厂商 ROM 会把非媒体流路由到听筒/扬声器。

### 2.2 三个真实风险（不是理论风险）

**R-1：厂商的"蓝牙音效/空间音频"可能绕过混音。** 部分机型开启"空间音频""耳机音效增强"后，会在 BT HAL 之前插入 DSP，改变混音行为。→ 对策：首次连接时检测并提示用户关闭；把该状态写进"排障"页。

**R-2：A2DP 挂起恢复。** 蓝牙链路空闲约 1–2s 会降功耗，恢复有 300ms+ 的延迟和爆音。这是"必须持续发静音帧"的根本原因，也是最容易被忽略的一条。

**R-3：手机侧 Wi-Fi 省电。** 息屏后 Wi-Fi 进入 power save，UDP 抖动从 2ms 涨到 50–200ms，jitter buffer 直接被冲爆。→ 需要 `WifiLock(WIFI_MODE_FULL_HIGH_PERF)` + 前台服务（见 §11.3）。

### 2.3 音画同步为什么做不到（必须让用户知道）

蓝牙 A2DP 的端到端延迟典型 **150–250ms**（SBC 编码 + 链路 + 接收端 jitter buffer），叠加本方案的 PC 采集/编码/网络/jitter buffer，总延迟现实值 **250–420ms**。

这意味着：

- 听音乐、听播客、听会议 → 完全无感 ✅
- 看视频 → 声音比画面晚 0.3 秒左右，肉眼可见 ❌
- 打游戏 → 完全不可用 ❌

**部分缓解手段**（不改架构，仅降低体感）：

1. 播放器侧补偿：mpv `--audio-delay=-0.35`、PotPlayer 的"音频延迟"、VLC 的音频同步滑块——把音频**提前**，正好抵消链路延迟。看本地视频时很有效。
2. 本方案自带一个"延迟微调"滑杆（±500ms），WriteIt 到播放器 API 不现实，但可以给用户一个"当前实测延迟"读数，方便手动对齐。

**结论写死：这个项目的正确卖点是"耳机单连接下也能听到电脑声音"，不是"低延迟"。** 如果用户真实需求是"打游戏/看电影要同步"，应当直接否定这个项目（改用支持多点的耳机，或买 USB 蓝牙发射器 + 双连接耳机）。

---

## 3. 技术选型核验表

图例：✅ 已核实成立 ｜ ⚠️ 成立但有坑/需调整 ｜ ❌ 不成立/应替换

### 3.1 Windows 端

| 组件 | v0.2 选型 | 核验结果 | 判定 | v1.0 决定 |
|---|---|---|---|---|
| 运行时 | C# / .NET 8 | .NET 8 LTS 支持截止 **2026-11-10**，已过期（[官方支持策略](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)） | ❌ | **.NET 10 LTS**（支持至 2028-11-14，[同上](https://dotnet.microsoft.com/zh-cn/platform/support/policy)） |
| 音频采集 | NAudio `WasapiLoopbackCapture` | NAudio 对 WASAPI loopback 的封装，可录指定输出设备全部系统音频；**2.1.0 起支持自定义采样率**（[官方文档](https://github.com/naudio/NAudio/blob/master/Docs/WasapiLoopbackCapture.md)） | ✅ | 保留。当前最新 2.2.x |
| 进程级采集 | WASAPI Process Loopback | 需 `ActivateAudioInterfaceAsync` + `AUDIOCLIENT_ACTIVATION_PARAMS`；**最低 Windows 10 Build 20348**（[MS Learn](https://learn.microsoft.com/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-process_loopback_mode)），NAudio 未封装 | ⚠️ | 远期特性，不进 MVP |
| Opus 编码 | Concentus（NuGet） | 最新 **2.2.3**；纯 C#；**与 libopus 位精确对齐**；**自带 libspeexdsp 重采样器移植**；作者自述**性能约为 libopus 的 40–50%**（[README](https://github.com/lostromb/concentus)） | ✅ | 保留。API：`OpusCodecFactory.CreateEncoder(sampleRate, numChannels, application)`；`AttemptToUseNativeLibrary` 可切原生 |
| 加密基元 | libsodium P/Invoke | 标准 libsodium **不提供** `crypto_spake_*`，SPAKE2+EE 在独立项目 [spake2-ee](https://github.com/jedisct1/spake2-ee) 中 | ❌ | 删除。改用 .NET 内置 `AesGcm` / `HKDF` |
| 会话加密 | Noise（noise-c） | 属实，但 MVP 不需要双层握手 | ⚠️ | 删除，见 §8 |
| 二维码 | QRCoder（NuGet） | 常用库，无争议 | ✅ | 保留 |
| 服务发现 | Zeroconf / UDP 广播 | 可用但无必要 | ⚠️ | MVP 删除：QR 直接带 `IP:端口` |

### 3.2 Android 端

| 组件 | v0.2 选型 | 核验结果 | 判定 | v1.0 决定 |
|---|---|---|---|---|
| 语言 | Kotlin | — | ✅ | Kotlin 2.x |
| 播放 | AAudio / Oboe | OpenSL ES **明确不推荐用于新设计**，官方推荐 Oboe/AAudio（[NDK 文档](https://developer.android.google.cn/ndk/guides/audio)） | ✅ 但过度设计 | MVP 用 **Java `AudioTrack`**；M4 视需求上 Oboe |
| 播放延迟 | 低延迟路径 | 低延迟/fast/MMAP 通道**要求输出设备支持**；路由到蓝牙时缓冲由 BT HAL 决定，"10–40ms" 不成立 | ❌ | 重新给预算（§6） |
| Opus 解码 | libopus JNI | 原生最优，但要配 NDK/CMake | ⚠️ | MVP 用 **Concentus Java**（同源，零 JNI），M2 再评估 |
| 加密 | libsodium JNI | 同 3.1，不可用 | ❌ | `javax.crypto` AES/GCM，零依赖 |
| 会话加密 | noise-java | [rweather/noise-java](https://github.com/rweather/noise-java) 存在，纯 Java 参考实现（与 noise-c 同作者） | ✅ | 不进 MVP；作为 §8 演进路线 |
| 服务发现 | NsdManager | 系统自带，但社区反馈解析失败/组播被禁等问题多 | ⚠️ | MVP 删除（QR 带 IP）；M4 若加，需 `MulticastLock` + jmDNS 备选 |
| 前台服务 | `FOREGROUND_SERVICE` + `mediaPlayback` | 标准做法 | ✅ | 保留，Android 14+ 需声明 `foregroundServiceType` |
| 密钥存储 | `EncryptedSharedPreferences` | **已弃用**（[API 文档标注 deprecated](https://developer.android.google.cn/reference/kotlin/androidx/security/crypto/package-summary)） | ❌ | **Keystore + DataStore** |
| targetSdk | 未指定 | **2026-08-31 起**新应用/更新必须 target **API 36**（[Play 要求](https://support.google.com/googleplay/android-developer/answer/11926878)） | ❌ | `compileSdk=36`, `targetSdk=36`, `minSdk=26` |

### 3.3 安全相关的事实修正

| v0.2 说法 | 事实 |
|---|---|
| "SPAKE2 是 IETF CFRG 发布的正式规范（RFC 草案）" | 已于 2023 年发布为 **RFC 9382（SPAKE2）/ RFC 9383（SPAKE2+）**，Informational |
| "libsodium 的 SPAKE2+EE 支持 crypto_spake_*" | 该 API 存在于 **spake2-ee 扩展库**，非 libsodium 标准发布；且面向"口令 + Argon2id 存储体"模型 |
| "Noise 被 WhatsApp、WireGuard 采用" | 属实（WireGuard 用 Noise_IKpsk2，WhatsApp 用 Noise_Pipes） |
| "noise-java 是参考实现，非生产级" | 属实，作者自述 reference implementation |
| "Concentus 性能为原生 40–50%" | 属实，作者 README 明确写出 |

---

## 4. 修订后的架构

```
┌──────────────────────── Windows 发送端（C# / .NET 10） ────────────────────────┐
│                                                                              │
│  WasapiLoopbackCapture ──► 格式统一 ──► 帧切分 ──► Opus 编码 ──► 加密 ──► UDP │
│  (系统混音, 48k)        float32→s16    20ms/帧     Concentus    AES-GCM   发送 │
│                                                                              │
│  ┌─────────────┐   ┌──────────────┐   ┌──────────────────────────────┐       │
│  │ QR 生成器    │   │ 会话管理      │   │ 状态机：IDLE→PAIRED→STREAMING │       │
│  │(IP:port+PSK)│   │ 重连/保活     │   │ 心跳 1s / 静音帧 20ms         │       │
│  └─────────────┘   └──────────────┘   └──────────────────────────────┘       │
│  防火墙规则 · 设备热插拔监听 · 托盘 UI                                          │
└──────────────────────────────────┬───────────────────────────────────────────┘
                                   │ UDP（局域网，仅下行）
┌──────────────────────────────────┴───────── Android 接收端（Kotlin） ─────────┐
│                                                                              │
│  UDP 收包 ──► 解密/防重放 ──► 抖动缓冲 ──► Opus 解码 ──► AudioTrack 播放      │
│               AES-GCM        → 自适应水位     Concentus    USAGE_MEDIA        │
│                              → ASRC ±0.5%                  (不申请焦点)       │
│                                                                              │
│  前台服务（mediaPlayback）· WifiLock(HIGH_PERF) · 通知栏控制（暂停/断开）      │
│  设置页：缓冲档位 / 实测延迟 / 断线诊断                                        │
└──────────────────────────────────┬───────────────────────────────────────────┘
                                   ▼
                        AudioFlinger 混音器（系统行为）
                                   ▲
                        手机本地音乐/视频 App
                                   ▼
                        A2DP 编码 ──► 蓝牙耳机（唯一输出）
```

**与 v0.2 的结构差异：** 去掉 NSD 发现层、去掉 SPAKE2/Noise 双层握手、去掉 libsodium 原生依赖、去掉 AAudio/Oboe NDK 依赖。组件数从 9 个降到 6 个，全部为纯托管代码。

---

## 5. 音频参数（写死，不允许各模块自行决定）

| 参数 | 值 | 理由 |
|---|---|---|
| 采样率 | 48000 Hz | Opus 原生支持；避免二次重采样 |
| 声道 | 2（立体声） | |
| 采样格式（线上） | PCM s16le 交错 | 简单、跨平台 |
| 帧长 | 20 ms（960 samples/ch） | Opus 标准；延迟与抗丢包的平衡点 |
| 编码 | Opus，`OPUS_APPLICATION_AUDIO` | |
| 码率 | 96 kbps（VBR 关闭，CBR） | CBR 让抖动更可预测 |
| 复杂度 | 10（可下调至 6 省 CPU） | |
| DTX | **关闭** | DTX 会在静音期停发，破坏"保活" |
| 带内 FEC | 开启 | 丢包时解码端可恢复 |
| 丢包隐藏 | 解码端 PLC（`Decode(null)`） | |
| 抖动缓冲 | 目标 60ms（3 帧），范围 40–120ms | 见 §7.4 |
| 时钟微调 | ASRC ±0.5% | 抵消晶振漂移 |

**为什么不用 44.1kHz：** 部分设备声卡是 44.1k，但 Opus 在 48k 下延迟特性最好；统一到 48k 后由 NAudio 重采样一次，代价 <1ms CPU。

---

## 6. 延迟预算（修订后，含"哪里省不掉"）

| 环节 | 现实值 | 可优化性 |
|---|---|---|
| WASAPI loopback 采集 | 10–20 ms | 共享模式引擎周期，可用 IAudioClient3 低周期（Win10+）压到 3–10ms |
| 重采样 + Opus 编码 | 25–35 ms | 帧长 20ms 是硬底；编码本身 <5ms |
| 局域网 UDP（5GHz） | 2–10 ms | Wi-Fi 6 更好；2.4G 会到 20–50ms |
| Jitter buffer | 40–80 ms | 可调；调小=延迟低但易爆音 |
| 解密 + 解码 + AudioTrack | 10–30 ms | AudioTrack 缓冲越小越低，但蓝牙路由下收益有限 |
| **PC → 手机（本方案）** | **≈ 90–175 ms** | |
| A2DP 编码 + 链路 + 耳机缓冲 | **150–250 ms** | **不可优化**（协议固有） |
| **PC → 耳机（端到端）** | **≈ 250–420 ms** | |

**验收标准改为：**
- 链路延迟（PC 进 → 手机 AudioTrack 出）**实测 ≤ 150ms**（可量化、可调优）
- 端到端延迟仅做**测量与显示**，不做指标承诺

测量方法：PC 播放 1kHz 短脉冲（10ms），手机用麦克风录音（或在 AudioTrack 写入侧打点 + 输出侧回环），波形互相关求峰值偏移绝对值。**M0 就要做这一步**，不要等写完代码才发现延迟不可接受。

---

## 7. 传输协议规格

### 7.1 设计原则

- **无连接、单向、UDP**：音频丢了就丢了，不重传（重传对实时音频是负收益）；用 PLC + FEC 兜底。
- **每个包可独立解密**：不做流式状态机，重启不卡死。
- **保活优先于省流**：无音频时也发静音帧。

### 7.2 包格式

所有多字节整数为**大端**。

```
音频包（加密后）:
 0      1      2              10             14          16
 +------+------+--------------+--------------+-----------+----------------+
 | type | flag |  seq (u64)   | ts_ms (u32)  | len (u16) | ciphertext     |
 +------+------+--------------+--------------+-----------+----------------+
                                                                  (len 字节,
                                                          末 16 字节为 GCM tag)

  type: 0x01 AUDIO / 0x02 SILENCE / 0x03 HELLO / 0x04 HELLO_ACK
        0x05 KEEPALIVE / 0x06 BYE / 0x07 CONFIG
  flag: bit0 = inband FEC 可用，bit1 = 立体声，bit2 = 静音帧
  seq : 单调递增，同时用作 GCM nonce 计数器（u64 → 12 字节 nonce 的高 8 字节）
  ts  : 采集端 48kHz 样本计数器换算的毫秒值（u32，回绕 49.7 天）
  len : 密文长度（含 tag）；AUDIO 包建议 ≤ 1200 字节（MTU 安全线）
```

- **AAD** = `type | flag | seq | ts` 前 16 字节（防头部篡改）
- **Nonce** = `session_rand(4B) || seq(8B)`，会话密钥派生时确定 `session_rand`
- 接收端以 `seq` 做重放窗口（64 包滑动窗口），重复/过旧包直接丢弃

### 7.3 握手（明文 + HMAC，一次往返）

```
Phone → PC : HELLO     { ver, session_rand, phone_nonce }
PC → Phone : HELLO_ACK { ver, ok/err, pc_nonce, hmac(psk_k, "ack"|session_rand|phone_nonce|pc_nonce) }
Phone      : 校验 hmac → 进入 STREAMING
```

- 密钥 `master = HKDF-SHA256(psk, salt="AudioBridge-v1", info="audio")`
- 音频方向密钥 `k_audio = HKDF(master, "downlink")`
- 单向设计：只有 PC 发音频，手机只发 HELLO/KEEPALIVE/BYE，简化状态机

**为什么不是每次连接都重新握手协商：** 同一个 PSK 长期使用会有 nonce 复用风险，因此每次连接都换 `session_rand`，nonce 空间随之重新开始；密钥由 `HKDF(psk, session_rand)` 派生。手机被解绑 = 删除 PSK，旧包一律解不开。

### 7.4 抖动缓冲策略

```
target = 3 帧 (60ms)  默认档
min    = 2 帧 (40ms)
max    = 6 帧 (120ms)

每个包到达:
  occupancy = buffered_frames
  if occupancy < min and 连续 3 帧欠载:
       target += 1 帧 (上限 max)，同时 ±0.3% ASRC 放缓消耗
  elif occupancy > max and 持续 2s:
       target -= 1 帧 (下限 min)，±0.3% ASRC 加速消耗
  if occupancy > max + 2: 丢弃最旧 1 帧（硬兜底）
```

**ASRC 用 Concentus 自带的 Speex 重采样器**（`SpeexResampler` / `ResamplerFactory`），两端同一套代码逻辑，行为一致。

### 7.5 时钟同步（可选增强）

PC 在 AUDIO 包的 `ts_ms` 里带自己的采集时刻。手机用**最小 RTT 滤波**估计时钟偏移（KEEPALIVE 往返），据此判断是否发生漂移，决定 ASRC 的调整方向与幅度。

**MVP 可以先不做**：靠 jitter buffer 的水位反馈做纯启发式调整（§7.4）已足够撑 1 小时以上；M5 再补。

---

## 8. 安全设计（简化版）

### 8.1 为什么砍掉 SPAKE2+

PAKE 解决的是"**低熵秘密**如何在不被离线爆破的前提下认证"。本方案里，配对秘密来自 **QR 码里的 32 字节 CSPRNG 随机数**——熵 256 bit，攻击者拿到 QR 才有意义，而拿到 QR 就等于拿到秘密本身，PAKE 再强也救不了。

SPAKE2 唯一多提供的保证是"**秘密本身不在网络上明文出现**"。但：

1. 我们的设计里 PSK 本来就不上线（只用于派生密钥和 HMAC）；
2. 引入 PAKE 需要引入 libsodium 的**非标准扩展库**、跨语言一致性验证、Argon2 参数协商——全是 bug 面；
3. 收益与成本不成比例。

**结论：MVP 用 PSK + AES-GCM；如果以后要"防截屏偷码"，再上 Noise NKpsk2（PSK 仍是那个 QR 秘密，但静态身份密钥做钉扎）。**

### 8.2 威胁模型（说清楚防什么、不防什么）

| 威胁 | 是否防御 | 机制 |
|---|---|---|
| 同局域网被动嗅探音频 | ✅ | AES-256-GCM |
| 同局域网主动注入伪造音频 | ✅ | GCM 认证 + seq 重放窗口 + AAD 绑定头部 |
| 重放昨天录到的包 | ✅ | session_rand 每次连接更新；旧会话包解不开 |
| 冒充 PC 骗手机连接 | ✅ | 手机只认已配对 PSK 派生密钥的 HELLO_ACK |
| 被人拍了屏幕上的 QR | ❌（60s 过期只能缩小窗口） | 二维码 60s 失效 + PC 端弹窗人工确认"允许 xxx 连接" |
| 手机/PC 已失陷（恶意软件） | ❌ | 不在威胁模型内 |
| 量子攻击 | ❌ | 不承诺后量子 |
| 公网中间人 | 不适用 | 只做局域网；跨网段需用户自行保证 |

### 8.3 密钥存储

| 端 | 存储位置 | 说明 |
|---|---|---|
| Windows | `%APPDATA%\AudioBridge\devices.json`，DPAPI（`ProtectedData.Protect`，`CurrentUser` 范围）加密 | 每台配对手机一条：`{name, psk, last_ip, paired_at}` |
| Android | **Android Keystore** 生成/保管包装密钥 + **DataStore** 存密文 | 不用已废弃的 `EncryptedSharedPreferences` |

---

## 9. 配对与连接流程

### 9.1 首次配对（3 步，全程离线）

```
PC 端：点击"添加设备"
  1. 生成 PSK = 32 字节 CSPRNG
  2. 读取本机局域网 IPv4 + 选定端口（默认 47811，可配置）
  3. 生成二维码： {"v":1,"ip":"192.168.1.23","port":47811,"psk":"<base64>","name":"DESKTOP-XXX"}
  4. 显示二维码，60s 倒计时；同时弹出确认框等待手机到来

手机端：扫描二维码
  5. 解析 JSON → 保存 PSK 到 Keystore 保护存储
  6. 发送 HELLO → 收到 HELLO_ACK → 校验 HMAC
  7. PC 弹窗："Pixel 8 请求连接，允许？" [允许]/[拒绝]
  8. 「允许」→ 双方进入 STREAMING，二维码关闭
```

**为什么 QR 里带 IP：** 省掉 mDNS 的全部坑（组播被禁、Android 12 解析失败、跨网段不可达）。代价是 PC 换 IP 后要重新扫码——用一个"上次 IP 优先、失败后扫描局域网 /24 段广播探测"的 fallback 兜住（M4 再加）。

**无摄像头降级：** PC 显示 6 位数字（PSK 前 3 字节的 base32）+ 4 个 emoji（后 4 字节映射），用户在手机端手动输入。**注意：这时的秘密熵降到约 40 bit，才需要 PAKE 或"仅允许局域网红外确认"。MVP 不做这个降级，直接要求有摄像头。**

### 9.2 日常连接（0 交互）

```
手机端启动 → 前台服务启动 → 尝试上次 IP
  成功：HELLO/HELLO_ACK（1 RTT，<20ms）→ STREAMING
  失败：重试 3 次（间隔 1s）→ 若"上次 IP"失效，提示"请重新扫码或检查网络"
PC 端：检测到 HELLO → 自动开始采集（可配置"需手动确认"）
```

### 9.3 断线恢复

| 触发 | 行为 |
|---|---|
| 手机 3s 收不到任何包 | 显示"连接中断"，保留最后缓冲 1s 后静音，不停止 AudioTrack |
| PC 5s 收不到 KEEPALIVE | 停止采集，UI 变灰，等待 HELLO |
| Wi-Fi 切换 AP | UDP 重发 HELLO，最多 10 次；同时 PC 端持续广播 `HELLO_ACK`（100ms 间隔，持续 5s）兜住"手机发不出去"的情况 |

---

## 10. 实现要点

### 10.1 Windows（C# / .NET 10）

```csharp
// 采集：loopback + 强制 48k/16bit/立体声
// 注意：直接设置 WaveFormat 会走 NAudio 内部转换，行为随版本变化；
//       建议按设备原生格式采集，再用 WdlResamplingSampleProvider 显式重采样，结果可预测。
var enumerator = new MMDeviceEnumerator();
var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
using var capture = new WasapiLoopbackCapture(device);
// capture.WaveFormat 为设备原格式（常见 float32/48k 或 float32/44.1k）
capture.DataAvailable += (s, e) => pcmRing.Write(e.Buffer, 0, e.BytesRecorded);
capture.StartRecording();
```

```csharp
// 编码（Concentus 2.2.x）
using Concentus;
using Concentus.Enums;
// 签名已核对（Concentus master / 2.2.x）：
//   CreateEncoder(int sampleRate, int numChannels, OpusApplication application = AUDIO, TextWriter logger = null)
IOpusEncoder enc = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
enc.Bitrate = 96000;
enc.Complexity = 10;
enc.UseInbandFEC = true;
enc.UseDTX = false;              // 大写 DTX；必须关闭，否则静音期停发
enc.UseVBR = false;              // CBR，抖动更可预测
Span<short> shortPcm = stackalloc short[960 * 2];   // 20ms 立体声
Span<byte> outBuf = stackalloc byte[1275];           // Opus 单帧上限
int n = enc.Encode(shortPcm, 960, outBuf, outBuf.Length);  // Encode(ReadOnlySpan<short>, frameSize, Span<byte>, maxBytes)
```

```csharp
// 加密（.NET 内置，零依赖）
using System.Security.Cryptography;
byte[] master = HKDF.DeriveKey(HashAlgorithmName.SHA256, psk, 32, salt: "AudioBridge-v1"u8.ToArray(), info: "audio"u8);
byte[] kAudio = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, salt: sessionRand, info: "downlink"u8);
// nonce = sessionRand[0..4] || seq(BE, 8B)
using var gcm = new AesGcm(kAudio, tagSizeInBytes: 16);
gcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
```

**要点：**
- 采集回调在 MMCSS 线程，**不要在里面做编码/加密**——丢进无锁环形缓冲，交给独立线程。回调里阻塞会导致系统音频爆音（影响用户其他应用，这是硬伤）。
- 设备热插拔：监听 `IMMNotificationClient.OnDefaultDeviceChanged`，切换设备要重建 capture 并向前端发 `CONFIG` 包（重复 3 次防丢），避免手机用错采样率。
- 独占模式（ASIO/WASAPI Exclusive）下的应用**采不到**，UI 要提示。
- DRM 内容（Netflix 等）受保护，采到的是静音——文档里写清楚，别让用户以为坏了。

### 10.2 Android（Kotlin）

```kotlin
// 播放：AudioTrack，48kHz/16bit/立体声，媒体流，不申请焦点
val attrs = AudioAttributes.Builder()
    .setUsage(AudioAttributes.USAGE_MEDIA)
    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
    .build()
val fmt = AudioFormat.Builder()
    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
    .setSampleRate(48000)
    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
    .build()
val track = AudioTrack.Builder()
    .setAudioAttributes(attrs)
    .setAudioFormat(fmt)
    .setTransferMode(AudioTrack.MODE_STREAM)
    .setBufferSizeInBytes(48000 * 2 * 1 /* 立体声 * 2B */ * 4 /* 4 帧 = 80ms */)
    .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY) // 尽力而为，蓝牙路由下不保证
    .build()
// 关键：绝不调用 AudioManager.requestAudioFocus(...)
```

**要点：**
- **不要申请 AudioFocus**。申请了会把用户正在听的音乐暂停——直接毁掉本项目的核心价值。副作用是系统可能把本应用音量与其他媒体一起调，这是期望行为。
- 息屏后必须保活：前台服务 + `WifiLock(WIFI_MODE_FULL_HIGH_PERF)` + `PowerManager.PartialWakeLock`（短时）。Android 13+ 需 `POST_NOTIFICATIONS` 才能显示通知。
- `AudioTrack.write()` 阻塞写在独立线程；**欠载时写静音帧**，不要 `pause()`/`flush()`（蓝牙会断流）。
- 蓝牙断开会话时（`AudioManager.ACTION_AUDIO_BECOMING_NOISY` / A2DP 断开），自动暂停并提示，不要静默继续播。
- 音量：使用 `STREAM_MUSIC` 音量，与手机音乐共用——用户调一次两个都变，符合直觉。

---

## 11. 必踩的坑（按概率排序）

### 11.1 Android：AudioFocus（后果最严重）
不申请焦点 → 与其他 App 共存；申请了 → 手机音乐被暂停，用户会认为"这 App 抢音频"。**这是最容易写错、后果最直接的一条。**

### 11.2 Android：蓝牙断流与爆音
空缓冲超过 ~1s，A2DP 会挂起；恢复时耳机侧 jitter buffer 重建，出现 200–500ms 静音和"咔"声。→ 持续写静音帧；缓冲欠载时 PLC 补 20ms 静音而非停止。

### 11.3 Android：Wi-Fi 省电
息屏 30s 后 Wi-Fi 进入 PSM，UDP 抖动暴涨。→ `WifiLock(HIGH_PERF)` + 前台服务。若厂商 ROM 更激进（小米/华为），需要引导用户加"自启动/后台无限制"白名单。

### 11.4 Windows：防火墙
首次运行必须能自动添加入站 UDP 规则（需管理员，用 `netsh advfirewall` 或 `INetFwPolicy2` COM），否则手机永远连不上，且错误信息是"超时"，非常难排查。→ 首次启动检测 + 引导，并把当前防火墙状态显示在诊断页。

### 11.5 Windows：采集格式漂移
声卡格式可能随时被其他应用改变（切到 44.1k / 24bit / 单声道），NAudio 会触发 `RecordingStopped` 或静默失声。→ 处理 `RecordingStopped` 事件自动重建；UI 显示当前格式。

### 11.6 双方：时钟漂移
不处理的话，15 分钟左右缓冲会被慢慢填满（PC 快）或抽干（PC 慢），周期性爆音或卡顿。→ §7.4 ASRC。

### 11.7 双端：`seq` 回绕
u64 不会回绕，但 `ts_ms` u32 会（49.7 天）。用 `(int32)(a - b)` 做差比较，别直接比大小。

---

## 12. 兼容性与环境

### 12.1 最低要求

| 项 | 要求 |
|---|---|
| Windows | Windows 10 2004（19041）+ ；采集用 loopback 不依赖 20348（那是进程级采集的门槛） |
| Android | 8.0（API 26）+；`compileSdk/targetSdk = 36`；`minSdk = 26` |
| 网络 | 同一子网；5GHz Wi-Fi 推荐（2.4G 抖动 20–50ms） |
| 耳机 | A2DP 支持（几乎所有）；**确认不支持多点连接** |

### 12.2 本机开发环境现状（已探测）

| 组件 | 状态 |
|---|---|
| Git 2.55 + GitHub CLI 2.106 | ✅ 已配置，账号 `idjixubiansu` |
| JDK 21（Temurin） | ✅ `D:\dev\jdk21` |
| Android SDK | ✅ `D:\devtools\android-sdk`，platforms 35/36、NDK 28.2、cmake、cmdline-tools 齐全 |
| Gradle | ✅ `D:\dev\gradle` |
| .NET | ⚠️ **只有运行时（8/10），没有 SDK** → 需装 .NET 10 SDK |
| Node 24 | ✅ |

### 12.3 兼容性矩阵（测试时必须覆盖）

| 维度 | 取值 |
|---|---|
| Windows 版本 | Win10 22H2、Win11 23H2+ |
| 声卡格式 | 44.1k/48k、16/24bit、立体声/单声道 |
| Android 版本 | 12、13、14、15、16 |
| 厂商 ROM | Pixel（原生）、小米/红米、华为、OPPO/vivo（各取一台） |
| 蓝牙编解码 | SBC、AAC、LDAC、aptX |
| Wi-Fi | 2.4G、5G、Wi-Fi 6 |
| 特殊状态 | 息屏、来电、蓝牙耳机自动关机、PC 锁屏 |

---

## 13. 目录结构

```
AudioBridge/
├── README.md
├── docs/
│   ├── 00-design.md            # 本文档
│   ├── 01-protocol.md          # 帧格式、握手、nonce、重放窗口（含字节级时序图）
│   ├── 02-latency.md           # 测量方法、仪器、数据表
│   ├── 03-windows-notes.md     # NAudio/WASAPI/防火墙踩坑
│   ├── 04-android-notes.md     # AudioTrack/前台服务/厂商 ROM 踩坑
│   ├── 05-security.md          # 威胁模型、密钥生命周期
│   └── 06-test-report.md       # 兼容性矩阵实测结果
├── src/
│   ├── windows/
│   │   ├── AudioBridge.App/          # WPF 托盘 + 二维码窗口
│   │   ├── AudioBridge.Capture/      # NAudio 封装 + 设备监听
│   │   ├── AudioBridge.Codec/        # Concentus 编解码 + SpeexResampler
│   │   ├── AudioBridge.Crypto/       # AES-GCM + HKDF + DPAPI
│   │   ├── AudioBridge.Transport/    # UDP 收发、会话状态机、保活
│   │   └── AudioBridge.Tests/        # xUnit：编解码往返、协议字节级、重放拒绝
│   └── android/
│       ├── app/                      # Compose UI（扫码、状态、诊断）
│       ├── core-audio/               # AudioTrack 播放引擎 + 环形缓冲
│       ├── core-net/                 # UDP + AES-GCM + 抖动缓冲
│       ├── core-codec/               # Concentus Java 解码
│       └── core-security/            # Keystore + DataStore
└── tools/
    └── latency-probe/          # 延迟测量脚本（M0 用）
```

**为什么 Windows 拆 6 个工程：** 编解码、加密、传输都可以**脱离 UI 单测**（回环测试：编码→加密→解密→解码→比对 PCM），这是这个项目唯一能保证正确性的办法。

---

## 14. 里程碑（修订）

| 阶段 | 内容 | 完成标准 | 预估 |
|---|---|---|---|
| **M0 可行性实测** | PC 播放 1kHz 脉冲 → 手机录音 → 互相关算延迟；不做任何产品代码 | 拿到端到端延迟真实数字；确认耳机不支持多点 | 0.5 天 |
| **M1 链路打通** | NAudio 采集 → UDP 裸 PCM → AudioTrack 播放 | 耳机里听到电脑声音，连续 10 分钟不炸 | 2–3 天 |
| **M2 编解码** | Concentus 编码/解码 → 96kbps | 带宽降到 ~100kbps；ABX 听不出劣化 | 2–3 天 |
| **M3 稳定性** | 抖动缓冲 + ASRC + 静音保活 + 重连 | 2 小时无爆音、无漂移、断 Wi-Fi 后 5s 内自恢复 | 3–4 天 |
| **M4 安全** | QR + PSK + AES-GCM + 重放窗口 + Keystore | 抓包看不到明文；重放被拒；密钥不外泄 | 2–3 天 |
| **M5 体验** | 前台服务保活、通知控制、诊断页、多设备 | 息屏 1 小时不断；换设备一次成功 | 3–4 天 |
| **M6 打磨** | 兼容性矩阵、延迟调优、安装包 | 矩阵全绿 | 3–5 天 |

**总计约 3 周（单人、熟悉 Android/C# 的前提下）。** 不熟的化按下限×2。

**关键顺序原则：M3（稳定性）必须早于 M4（安全）。** 先证明音频链路稳，再叠安全层；反过来会在"到底是网络抖还是解密失败"里耗尽时间。

---

## 15. 测试计划

| 类别 | 用例 | 通过标准 |
|---|---|---|
| 单元 | 协议包字节级编解码、nonce 唯一性、重放窗口 | 100% 覆盖头部字段 |
| 单元 | PCM → Opus → PCM 往返（双端实现交叉验证） | 误差 < -40dBFS |
| 集成 | 端到端延迟 | 链路 ≤150ms（P50），报 P95 |
| 集成 | 60 分钟连续播放 | 无爆音、缓冲水位稳定在 40–80ms |
| 集成 | 拔网线 5s / 切 AP / 断蓝牙 | 5s 内自恢复，无需人工操作 |
| 集成 | 手机播音乐 + 电脑播音乐 | 两路同时清晰，音量比可调 |
| 安全 | 同网段伪造 PC 发 HELLO_ACK | 手机拒连并提示"认证失败" |
| 安全 | 重放旧会话抓包 | 全部丢弃 |
| 安全 | 抓包分析 | `tshark` 中无 PCM 明文特征 |
| 兼容 | §12.3 矩阵 | 全绿；失败项记录到 06-test-report.md |

---

## 16. 风险登记表

| # | 风险 | 概率 | 影响 | 触发信号 | 对策 |
|---|---|---|---|---|---|
| 1 | 耳机其实支持多点 | 中 | 项目无意义 | M0 发现 | 立即终止，改用系统多点 |
| 2 | 用户真实需求是音画同步 | 中 | 方案不可用 | M0 拿到 >250ms 延迟后用户不满 | 明确告知；提供播放器侧补偿；仍不满则终止 |
| 3 | 厂商 ROM 杀后台 | 高 | 息屏断流 | M5 测试 | 白名单引导 + `dumpsys deviceidle` 诊断 |
| 4 | 厂商"音效增强"绕过混音 | 中 | 声音被处理/丢失 | 特定机型无声 | 检测 + 引导关闭；记录到兼容表 |
| 5 | 2.4G Wi-Fi 抖动过大 | 中 | 频繁爆音 | P95 延迟 >80ms | 提示切 5G；加大缓冲档位 |
| 6 | Concentus CPU 占用高 | 低 | 低端机卡顿 | 编码线程 CPU >30% | `AttemptToUseNativeLibrary` 或降复杂度 |
| 7 | 蓝牙 LE Audio 普及后前提变化 | 低 | 方案过时 | 2–3 年内 | LE Audio 支持多路音频，项目自然退役 |
| 8 | 维护成本 | 中 | 项目烂尾 | — | 拆成可独立测试的工程；M1 就能听到声音，保持正反馈 |

---

## 17. 待决策事项（需要你拍板）

1. **耳机型号 + 是否支持多点？**（决定项目是否继续）
2. **主要用途：听音乐/会议，还是看视频/游戏？**（决定延迟目标是否存在硬需求）
3. **手机型号 + Android 版本？**（决定兼容性基线和厂商 ROM 坑）
4. **仓库名与可见性**：`audio-bridge` 还是 `耳机APP`？公开 or 私有？
5. **是否要 Windows 之外的第二个发送端**（macOS/Linux）？如果有可能，协议层要留 C 实现的口子。

---

## 附录 A：术语表

| 术语 | 含义 |
|---|---|
| WASAPI loopback | Windows 的"回环采集"：录制声卡输出而非麦克风 |
| A2DP | 蓝牙高级音频分发协议，单向、有损、带固定延迟 |
| AudioFlinger | Android 音频服务，负责将多路播放流混音后送 HAL |
| AAudio / Oboe | Android 原生低延迟音频 API / 其 C++ 封装 |
| PLC | Packet Loss Concealment，丢包隐藏（用前一帧外推） |
| FEC | Forward Error Correction，前向纠错（Opus 带内 FEC） |
| ASRC | Asynchronous Sample Rate Conversion，异步采样率转换，用于时钟漂移补偿 |
| PAKE | Password-Authenticated Key Exchange，如 SPAKE2 |
| PSK | Pre-Shared Key，预共享密钥 |
| NSD | Network Service Discovery，Android 的 mDNS/服务发现 API |
| MMCSS | Windows 多媒体类调度服务（音频线程优先级） |

## 附录 B：参考链接

- .NET 支持策略：https://dotnet.microsoft.com/zh-cn/platform/support/policy
- NAudio WasapiLoopbackCapture 文档：https://github.com/naudio/NAudio/blob/master/Docs/WasapiLoopbackCapture.md
- Concentus（C#/Java Opus）：https://github.com/lostromb/concentus ｜ NuGet: https://www.nuget.org/packages/Concentus
- WASAPI 进程级 loopback（Build 20348+）：https://learn.microsoft.com/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-process_loopback_mode
- libsodium SPAKE2+ 讨论（为何不在公开 API）：https://github.com/jedisct1/libsodium/discussions/1483
- spake2-ee 扩展库：https://github.com/jedisct1/spake2-ee
- noise-java：https://github.com/rweather/noise-java
- Android 高性能音频（Oboe/AAudio）：https://developer.android.google.cn/ndk/guides/audio
- Android 低延迟音频指南：https://developer.android.google.cn/games/sdk/oboe/low-latency-audio
- androidx.security.crypto 弃用：https://developer.android.google.cn/reference/kotlin/androidx/security/crypto/package-summary
- Google Play target API 要求：https://support.google.com/googleplay/android-developer/answer/11926878
- RFC 9382 (SPAKE2)：https://www.rfc-editor.org/rfc/rfc9382
- RFC 9383 (SPAKE2+)：https://www.rfc-editor.org/rfc/rfc9383

## 7. 实测记录

设备：Windows 笔记本（Realtek 扬声器做采集源）+ 荣耀 WIN PRO MAX+（MagicOS）+ FIIO BTR11（AAC）。

### 7.1 PC 端链路（本机 loopback，2026-12-12）

| 项目 | 实测 |
| --- | --- |
| 发送帧率 | 49.6–50.7 帧/s（20ms 帧） |
| 收包率 | 50 pkt/s，丢包 ≈ 0 |
| UDP RTT（手机回 PONG） | 15–16 ms，偶发 63/94 ms |
| 抖动缓冲深度 | 2–3 帧（40–60ms） |

PC 侧总开销 = 采集攒帧 ~20ms + 网络 ~10ms + 抖动缓冲 40ms ≈ **70ms**，可精确控制。

### 7.2 手机 → 耳机（App 内自测，5 次哒声一致投票）

测法：同一套 AudioTrack（USAGE_MEDIA/MUSIC）连放 5 个 30ms 1kHz 脉冲，麦克风近场录音，
1kHz 窄带能量（Goertzel）找峰，与播放头 `getPlaybackHeadPosition()` 对齐。
量的是"App 把这一帧交给系统"到"声音进耳朵"，含 AudioTrack 缓冲 + 蓝牙编码传输 + 空气 + 麦克风。

| 配置 | 单程延迟 | 一致性 |
| --- | --- | --- |
| AAC，普通 AudioTrack（16000 帧缓冲） | **370 ms** | 5/5，每下都是 +370 |
| AAC，`PERFORMANCE_MODE_LOW_LATENCY` | **290 ms**（280/300/300/300/290） | 5/5，离散 ±10ms |

结论：

1. 低延迟播放模式在 A2DP 上**确实有效**，省了约 80ms（缓冲从 App 侧挪走了）；
2. 剩余 ~290ms 是 AAC 编码 + 蓝牙栈 + BTR11 解码缓冲的固有开销，App 侧已无可压缩空间；
3. 端到端现实值与本文档 §2.3 的估计（250–420ms）一致：**70 + 290 ≈ 360ms**；
4. 想再往下必须换传输：LE Audio/LC3（~50–100ms）、aptX LL（~40ms）、或直接有线。SBC/AAC 的 A2DP 到不了 150ms 以内。

使用者判断（2026-12-12）："这个延迟很可以了，跟我之前的蓝牙耳机接近，如果后续能稳定做到这个延迟就完全足够。"
因此 300ms 的目标按"手机侧 ≤300ms、端到端 ≤400ms"重新定义，不再追求 <150ms。