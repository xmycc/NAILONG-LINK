package com.nailong.link.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.MotionEvent
import android.view.SurfaceHolder
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.nailong.link.crypto.DeviceIdentity
import com.nailong.link.databinding.ActivityStreamBinding
import com.nailong.link.media.AudioPlayer
import com.nailong.link.media.VideoDecoder
import com.nailong.link.network.HostProfile
import com.nailong.link.network.NailongClient
import com.nailong.link.network.ProfileStore
import com.nailong.link.protocol.Protocol
import org.json.JSONObject
import java.security.MessageDigest

class StreamActivity : AppCompatActivity(), NailongClient.Listener, SurfaceHolder.Callback {
    private lateinit var binding: ActivityStreamBinding
    private lateinit var store: ProfileStore
    private lateinit var identity: DeviceIdentity
    private lateinit var profile: HostProfile
    private lateinit var client: NailongClient
    private lateinit var touchHandler: TouchInputHandler

    private val audioPlayer = AudioPlayer()
    private var videoDecoder: VideoDecoder? = null
    private val mainHandler = Handler(Looper.getMainLooper())

    @Volatile private var streamW = 2560
    @Volatile private var streamH = 1600
    @Volatile private var streamIsH264 = false
    @Volatile private var surfaceReady = false
    @Volatile private var latestVideoFrameSeq: Long = 0L
    @Volatile private var allowVirtualKeyboard = true
    @Volatile private var stickyModifiers = 0
    private var syncingRemoteSwitches = false
    private var lastClipHash = ""

    private var orbDownRawX = 0f
    private var orbDownRawY = 0f
    private var orbStartX = 0f
    private var orbStartY = 0f
    private var orbMoved = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityStreamBinding.inflate(layoutInflater)
        setContentView(binding.root)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        applyImmersiveFullscreen()

        store = ProfileStore(this)
        identity = DeviceIdentity(this)
        val pid = intent.getStringExtra("profile_id")
        profile = store.listProfiles().firstOrNull { it.id == pid } ?: run {
            Toast.makeText(this, "未找到主机档案", Toast.LENGTH_SHORT).show()
            finish()
            return
        }

        touchHandler = TouchInputHandler(
            sendInput = { client.sendInput(it) },
            getStreamSize = { Pair(streamW, streamH) },
            onThreeFingerUnlock = {
                runOnUiThread {
                    if (touchHandler.viewOnlyLocked) {
                        touchHandler.viewOnlyLocked = false
                        binding.swViewLock.isChecked = false
                        updateKeyboardButtonVisibility()
                        Toast.makeText(this, "已解锁防误触模式", Toast.LENGTH_SHORT).show()
                    }
                    toggleDrawer()
                }
            }
        )

        binding.videoSurface.holder.addCallback(this)
        binding.videoSurface.setOnTouchListener(touchHandler)
        binding.crispOverlay.setOnTouchListener(touchHandler)

        setupFloatingOrbAndDrawer()
        setupVirtualKeyboard()
        buildCompactPcKeyboard()

        client = NailongClient(identity, profile, this)
        client.rxFpsProvider = { videoDecoder?.currentFps ?: 0.0 }
        client.decodeMsProvider = { videoDecoder?.avgDecodeMs ?: 0.0 }
        client.connect()
    }

    private fun applyImmersiveFullscreen() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val ctrl = WindowCompat.getInsetsController(window, binding.root)
        ctrl.hide(WindowInsetsCompat.Type.systemBars())
        ctrl.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            applyImmersiveFullscreen()
            pushClipboardIfChanged(silent = true)
        }
    }

    private fun setupFloatingOrbAndDrawer() {
        binding.floatingOrb.setOnTouchListener { v, ev ->
            when (ev.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    orbDownRawX = ev.rawX; orbDownRawY = ev.rawY
                    orbStartX = v.x; orbStartY = v.y
                    orbMoved = false
                    v.alpha = 1f
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    val dx = ev.rawX - orbDownRawX
                    val dy = ev.rawY - orbDownRawY
                    if (kotlin.math.abs(dx) > 10f || kotlin.math.abs(dy) > 10f) orbMoved = true
                    if (orbMoved) {
                        v.x = (orbStartX + dx).coerceIn(0f, (binding.streamRoot.width - v.width).toFloat())
                        v.y = (orbStartY + dy).coerceIn(0f, (binding.streamRoot.height - v.height).toFloat())
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    if (!orbMoved) toggleDrawer()
                    mainHandler.postDelayed({ binding.floatingOrb.alpha = 0.55f }, 2500L)
                    true
                }
                else -> false
            }
        }

        binding.btnCloseDrawer.setOnClickListener { binding.controlDrawer.visibility = View.GONE }
        binding.btnOpenVirtualKeyboard.setOnClickListener {
            binding.controlDrawer.visibility = View.GONE
            openSystemVirtualKeyboard()
        }
        binding.btnQuickKeyboard.setOnClickListener {
            if (binding.keyboardAccessoryBar.visibility == View.VISIBLE || binding.builtinPcKeyboard.visibility == View.VISIBLE) {
                hideAllVirtualKeyboards()
            } else {
                openSystemVirtualKeyboard()
            }
        }

        binding.presetCode.setOnClickListener { sendPreset("code") }
        binding.presetVideo.setOnClickListener { sendPreset("video") }
        binding.presetGame.setOnClickListener { sendPreset("game") }
        binding.presetRemote.setOnClickListener { sendPreset("remote") }

        binding.res2560.setOnClickListener { sendResolution(2560, 1600) }
        binding.res1920.setOnClickListener { sendResolution(1920, 1200) }
        binding.res1600.setOnClickListener { sendResolution(1600, 1000) }
        binding.res1280.setOnClickListener { sendResolution(1280, 800) }

        binding.hostScreenNormal.setOnClickListener { sendHostScreenMode("none") }
        binding.hostScreenOff.setOnClickListener { sendHostScreenMode("turn_off") }
        binding.hostScreenSaver.setOnClickListener { sendHostScreenMode("screensaver") }

        binding.swTabletOnlyInput.setOnCheckedChangeListener { _, checked ->
            if (!syncingRemoteSwitches) {
                client.sendConfigChange(JSONObject().put("tabletOnlyInput", checked))
                Toast.makeText(this, if (checked) "已请求锁定本机物理键鼠" else "已请求解除本机键鼠锁定", Toast.LENGTH_SHORT).show()
            }
        }
        binding.swTouch.setOnCheckedChangeListener { _, checked -> touchHandler.touchEnabled = checked }
        binding.swViewLock.setOnCheckedChangeListener { _, checked ->
            touchHandler.viewOnlyLocked = checked
            updateKeyboardButtonVisibility()
            if (checked) {
                hideAllVirtualKeyboards()
                binding.controlDrawer.visibility = View.GONE
                Toast.makeText(this, "已开启防误触纯观看锁（三指长按解锁）", Toast.LENGTH_SHORT).show()
            }
        }
        binding.swAudio.setOnCheckedChangeListener { _, checked ->
            if (!syncingRemoteSwitches) {
                audioPlayer.muted = !checked
                client.sendConfigChange(JSONObject().put("audioEnabled", checked))
            }
        }
        binding.swHud.setOnCheckedChangeListener { _, checked ->
            binding.txtPerfHud.visibility = if (checked) View.VISIBLE else View.GONE
        }
        binding.swShortcuts.setOnCheckedChangeListener { _, checked ->
            binding.shortcutBar.visibility = if (checked) View.VISIBLE else View.GONE
        }

        binding.btnPushClipboard.setOnClickListener { pushClipboardIfChanged(silent = false) }
        binding.btnRefreshFrame.setOnClickListener {
            binding.crispOverlay.visibility = View.GONE
            client.requestKeyframe("manual_refresh")
        }
        binding.btnDisconnect.setOnClickListener {
            client.disconnect()
            finish()
        }
    }

    private fun setupVirtualKeyboard() {
        binding.pcKeyboardInput.sendInput = { client.sendInput(it) }
        binding.pcKeyboardInput.getActiveModifiers = { stickyModifiers }
        binding.pcKeyboardInput.onModifiersConsumed = { runOnUiThread { clearStickyModifiers() } }

        // Shortcut bar
        binding.keyEsc.setOnClickListener { sendVkWithSticky(0x1B) }
        binding.keyWin.setOnClickListener { sendVkWithSticky(0x5B) }
        binding.keyCopy.setOnClickListener { client.sendInput(Protocol.buildKeyCombo(VirtualKeyboardHelper.MOD_CTRL, 0x43)) }
        binding.keyPaste.setOnClickListener { client.sendInput(Protocol.buildKeyCombo(VirtualKeyboardHelper.MOD_CTRL, 0x56)) }
        binding.keyAltTab.setOnClickListener { client.sendInput(Protocol.buildKeyCombo(VirtualKeyboardHelper.MOD_ALT, 0x09)) }
        binding.keyIme.setOnClickListener { openSystemVirtualKeyboard() }

        // Accessory bar sticky modifiers
        binding.accCtrl.setOnClickListener { toggleStickyModifier(VirtualKeyboardHelper.MOD_CTRL) }
        binding.accAlt.setOnClickListener { toggleStickyModifier(VirtualKeyboardHelper.MOD_ALT) }
        binding.accShift.setOnClickListener { toggleStickyModifier(VirtualKeyboardHelper.MOD_SHIFT) }
        binding.accWin.setOnClickListener { toggleStickyModifier(VirtualKeyboardHelper.MOD_WIN) }

        // Accessory bar keys
        binding.accEsc.setOnClickListener { sendVkWithSticky(0x1B) }
        binding.accTab.setOnClickListener { sendVkWithSticky(0x09) }
        binding.accBksp.setOnClickListener { sendVkWithSticky(0x08) }
        binding.accDel.setOnClickListener { sendVkWithSticky(0x2E) }
        binding.accEnter.setOnClickListener { sendVkWithSticky(0x0D) }
        binding.accLeft.setOnClickListener { sendVkWithSticky(0x25) }
        binding.accUp.setOnClickListener { sendVkWithSticky(0x26) }
        binding.accDown.setOnClickListener { sendVkWithSticky(0x28) }
        binding.accRight.setOnClickListener { sendVkWithSticky(0x27) }
        binding.accHome.setOnClickListener { sendVkWithSticky(0x24) }
        binding.accEnd.setOnClickListener { sendVkWithSticky(0x23) }

        binding.accToggleFullKb.setOnClickListener {
            if (binding.builtinPcKeyboard.visibility == View.VISIBLE) {
                binding.builtinPcKeyboard.visibility = View.GONE
                openSystemVirtualKeyboard()
            } else {
                hideSystemImeOnly()
                binding.builtinPcKeyboard.visibility = View.VISIBLE
                binding.keyboardAccessoryBar.visibility = View.VISIBLE
            }
        }
        binding.accHideKb.setOnClickListener { hideAllVirtualKeyboards() }
    }

    private fun buildCompactPcKeyboard() {
        val rows: List<List<Triple<String, Int, Float>>> = listOf(
            listOf(
                Triple("Esc", 0x1B, 1.2f), Triple("F1", 0x70, 1f), Triple("F2", 0x71, 1f), Triple("F3", 0x72, 1f),
                Triple("F4", 0x73, 1f), Triple("F5", 0x74, 1f), Triple("F6", 0x75, 1f), Triple("F7", 0x76, 1f),
                Triple("F8", 0x77, 1f), Triple("F9", 0x78, 1f), Triple("F10", 0x79, 1f), Triple("F11", 0x7A, 1f),
                Triple("F12", 0x7B, 1f), Triple("Del", 0x2E, 1.3f)
            ),
            listOf(
                Triple("`", 0xC0, 1f), Triple("1", 0x31, 1f), Triple("2", 0x32, 1f), Triple("3", 0x33, 1f),
                Triple("4", 0x34, 1f), Triple("5", 0x35, 1f), Triple("6", 0x36, 1f), Triple("7", 0x37, 1f),
                Triple("8", 0x38, 1f), Triple("9", 0x39, 1f), Triple("0", 0x30, 1f), Triple("-", 0xBD, 1f),
                Triple("=", 0xBB, 1f), Triple("Bksp", 0x08, 1.7f)
            ),
            listOf(
                Triple("Tab", 0x09, 1.4f), Triple("Q", 0x51, 1f), Triple("W", 0x57, 1f), Triple("E", 0x45, 1f),
                Triple("R", 0x52, 1f), Triple("T", 0x54, 1f), Triple("Y", 0x59, 1f), Triple("U", 0x55, 1f),
                Triple("I", 0x49, 1f), Triple("O", 0x4F, 1f), Triple("P", 0x50, 1f), Triple("[", 0xDB, 1f),
                Triple("]", 0xDD, 1f), Triple("\\", 0xDC, 1.3f)
            ),
            listOf(
                Triple("Shift", -VirtualKeyboardHelper.MOD_SHIFT, 1.8f),
                Triple("A", 0x41, 1f), Triple("S", 0x53, 1f), Triple("D", 0x44, 1f), Triple("F", 0x46, 1f),
                Triple("G", 0x47, 1f), Triple("H", 0x48, 1f), Triple("J", 0x4A, 1f), Triple("K", 0x4B, 1f),
                Triple("L", 0x4C, 1f), Triple(";", 0xBA, 1f), Triple("'", 0xDE, 1f),
                Triple("Enter", 0x0D, 1.9f)
            ),
            listOf(
                Triple("Ctrl", -VirtualKeyboardHelper.MOD_CTRL, 1.4f),
                Triple("Win", -VirtualKeyboardHelper.MOD_WIN, 1.2f),
                Triple("Alt", -VirtualKeyboardHelper.MOD_ALT, 1.2f),
                Triple("Space", 0x20, 4.8f),
                Triple("←", 0x25, 1.1f), Triple("↑", 0x26, 1.1f), Triple("↓", 0x28, 1.1f), Triple("→", 0x27, 1.1f),
                Triple("中文", -999, 1.4f)
            )
        )

        val container = binding.builtinPcKeyboard
        container.removeAllViews()
        val dp = { v: Float -> TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, resources.displayMetrics).toInt() }

        for (row in rows) {
            val rowLayout = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    dp(38f)
                ).apply { topMargin = dp(3f) }
            }
            for ((label, code, weight) in row) {
                val key = TextView(this).apply {
                    text = label
                    gravity = Gravity.CENTER
                    textSize = 12f
                    setTextColor(if (code == -999) Color.parseColor("#F5C518") else Color.parseColor("#F2F4F8"))
                    background = GradientDrawable().apply {
                        setColor(Color.parseColor(if (code < 0) "#2A3248" else "#1E2433"))
                        cornerRadius = dp(6f).toFloat()
                    }
                    layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.MATCH_PARENT, weight).apply {
                        marginStart = dp(2f)
                        marginEnd = dp(2f)
                    }
                    setOnClickListener {
                        when {
                            code == -999 -> {
                                binding.builtinPcKeyboard.visibility = View.GONE
                                openSystemVirtualKeyboard()
                            }
                            code < 0 -> toggleStickyModifier(-code)
                            else -> sendVkWithSticky(code)
                        }
                    }
                }
                rowLayout.addView(key)
            }
            container.addView(rowLayout)
        }
    }

    private fun openSystemVirtualKeyboard() {
        if (!allowVirtualKeyboard) {
            Toast.makeText(this, "电脑端已禁用虚拟键盘输入", Toast.LENGTH_SHORT).show()
            return
        }
        binding.builtinPcKeyboard.visibility = View.GONE
        binding.keyboardAccessoryBar.visibility = View.VISIBLE
        binding.btnQuickKeyboard.visibility = View.GONE
        binding.pcKeyboardInput.requestFocus()
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.showSoftInput(binding.pcKeyboardInput, InputMethodManager.SHOW_IMPLICIT)
    }

    private fun hideSystemImeOnly() {
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.hideSoftInputFromWindow(binding.pcKeyboardInput.windowToken, 0)
        applyImmersiveFullscreen()
    }

    private fun hideAllVirtualKeyboards() {
        binding.builtinPcKeyboard.visibility = View.GONE
        binding.keyboardAccessoryBar.visibility = View.GONE
        clearStickyModifiers()
        hideSystemImeOnly()
        updateKeyboardButtonVisibility()
    }

    private fun toggleStickyModifier(flag: Int) {
        stickyModifiers = stickyModifiers xor flag
        updateStickyModifierUi()
    }

    private fun clearStickyModifiers() {
        stickyModifiers = 0
        updateStickyModifierUi()
    }

    private fun updateStickyModifierUi() {
        fun style(btn: Button, flag: Int) {
            val active = (stickyModifiers and flag) != 0
            btn.setTextColor(if (active) Color.parseColor("#12141A") else Color.WHITE)
            btn.setBackgroundColor(if (active) Color.parseColor("#F5C518") else Color.TRANSPARENT)
        }
        style(binding.accCtrl, VirtualKeyboardHelper.MOD_CTRL)
        style(binding.accAlt, VirtualKeyboardHelper.MOD_ALT)
        style(binding.accShift, VirtualKeyboardHelper.MOD_SHIFT)
        style(binding.accWin, VirtualKeyboardHelper.MOD_WIN)
    }

    private fun sendVkWithSticky(vk: Int) {
        if (!allowVirtualKeyboard) return
        val mods = stickyModifiers
        client.sendInput(Protocol.buildKeyCombo(mods, vk, 2))
        if (mods != 0) clearStickyModifiers()
    }

    private fun updateKeyboardButtonVisibility() {
        val show = allowVirtualKeyboard && !touchHandler.viewOnlyLocked &&
            binding.keyboardAccessoryBar.visibility != View.VISIBLE &&
            binding.builtinPcKeyboard.visibility != View.VISIBLE
        binding.btnQuickKeyboard.visibility = if (show) View.VISIBLE else View.GONE
        binding.btnOpenVirtualKeyboard.isEnabled = allowVirtualKeyboard
        binding.btnOpenVirtualKeyboard.alpha = if (allowVirtualKeyboard) 1f else 0.45f
    }

    private fun toggleDrawer() {
        binding.controlDrawer.visibility =
            if (binding.controlDrawer.visibility == View.VISIBLE) View.GONE else View.VISIBLE
    }

    private fun sendPreset(id: String) {
        if (id == "game" || id == "video") binding.crispOverlay.visibility = View.GONE
        client.sendConfigChange(JSONObject().put("preset", id))
        Toast.makeText(this, "已切换预设", Toast.LENGTH_SHORT).show()
    }

    private fun sendResolution(w: Int, h: Int) {
        binding.crispOverlay.visibility = View.GONE
        client.sendConfigChange(JSONObject().put("width", w).put("height", h).put("fps", 60))
        restartDecoder(w, h, streamIsH264)
    }

    private fun sendHostScreenMode(mode: String) {
        client.sendConfigChange(JSONObject().put("hostScreenMode", mode))
        val msg = when (mode) {
            "turn_off" -> "已请求熄灭本机屏幕"
            "screensaver" -> "已请求本机进入屏保"
            else -> "已请求恢复本机屏幕"
        }
        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
    }

    private fun pushClipboardIfChanged(silent: Boolean) {
        runCatching {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val text = cm.primaryClip?.getItemAt(0)?.coerceToText(this)?.toString() ?: return
            if (text.isEmpty() || text.length > 65536) return
            val h = sha256(text)
            if (silent && h == lastClipHash) return
            lastClipHash = h
            client.sendClipboard(text)
            if (!silent) Toast.makeText(this, "已同步剪贴板到电脑", Toast.LENGTH_SHORT).show()
        }
    }

    private fun restartDecoder(w: Int, h: Int, isH264: Boolean) {
        streamW = w
        streamH = h
        streamIsH264 = isH264
        videoDecoder?.stop()
        videoDecoder = null
        if (!surfaceReady) return
        val surf = binding.videoSurface.holder.surface ?: return
        runCatching {
            videoDecoder = VideoDecoder(surf, w, h, isH264) {
                runOnUiThread { binding.txtStatusBanner.visibility = View.GONE }
            }.also { it.start() }
            client.requestKeyframe("decoder_ready")
        }.onFailure { err ->
            runOnUiThread {
                Toast.makeText(this, "硬件解码器初始化失败: ${err.message}", Toast.LENGTH_LONG).show()
            }
        }
    }

    // SurfaceHolder.Callback
    override fun surfaceCreated(holder: SurfaceHolder) {
        surfaceReady = true
        restartDecoder(streamW, streamH, streamIsH264)
    }
    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {}
    override fun surfaceDestroyed(holder: SurfaceHolder) {
        surfaceReady = false
        videoDecoder?.stop()
        videoDecoder = null
    }

    // NailongClient.Listener
    override fun onConnecting(endpointLabel: String) {
        runOnUiThread {
            binding.txtStatusBanner.visibility = View.VISIBLE
            binding.txtStatusBanner.text = endpointLabel
        }
    }

    override fun onConnected(
        serverName: String,
        width: Int,
        height: Int,
        codec: String,
        preset: String,
        audioEnabled: Boolean,
        hostScreenMode: String,
        tabletOnlyInput: Boolean,
        allowVirtualKeyboard: Boolean
    ) {
        store.clearPendingPin(profile.id)
        this.allowVirtualKeyboard = allowVirtualKeyboard
        runOnUiThread {
            syncingRemoteSwitches = true
            binding.txtStatusBanner.text = "已连接 $serverName，等待首帧画面..."
            binding.swAudio.isChecked = audioEnabled
            binding.swTabletOnlyInput.isChecked = tabletOnlyInput
            syncingRemoteSwitches = false
            updateKeyboardButtonVisibility()
            audioPlayer.muted = !audioEnabled
            audioPlayer.start()
            restartDecoder(width, height, codec.equals("h264", ignoreCase = true))
        }
    }

    override fun onVideoFrame(data: ByteArray, frameSeq: Long, captureTsUs: Long, isKeyframe: Boolean, isH264: Boolean) {
        if (frameSeq > latestVideoFrameSeq) latestVideoFrameSeq = frameSeq
        if (binding.crispOverlay.visibility == View.VISIBLE) {
            runOnUiThread { binding.crispOverlay.visibility = View.GONE }
        }
        if (isH264 != streamIsH264) {
            runOnUiThread { restartDecoder(streamW, streamH, isH264) }
        }
        videoDecoder?.submitFrame(data, captureTsUs, isKeyframe)
    }

    override fun onAudioFrame(opusBytes: ByteArray, frameSeq: Long) {
        audioPlayer.playOpusFrame(opusBytes, frameSeq)
    }

    override fun onCrispFrame(pngBytes: ByteArray, frameSeq: Long, width: Int, height: Int) {
        if (frameSeq < latestVideoFrameSeq) return
        val bmp = BitmapFactory.decodeByteArray(pngBytes, 0, pngBytes.size) ?: return
        runOnUiThread {
            if (frameSeq >= latestVideoFrameSeq) {
                binding.crispOverlay.setImageBitmap(bmp)
                binding.crispOverlay.visibility = View.VISIBLE
            }
        }
    }

    override fun onRemoteClipboard(text: String) {
        lastClipHash = sha256(text)
        runOnUiThread {
            runCatching {
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                cm.setPrimaryClip(ClipData.newPlainText("NAILONG LINK", text))
            }
        }
    }

    override fun onStatsUpdated(stats: NailongClient.StatsSnapshot) {
        allowVirtualKeyboard = stats.allowVirtualKeyboard
        val fps = videoDecoder?.currentFps ?: 0.0
        val decMs = videoDecoder?.avgDecodeMs ?: 0.0
        val modeTag = if (binding.crispOverlay.visibility == View.VISIBLE) "4:4:4静止" else if (stats.isIdlePowerSave) "节能" else stats.activePreset.uppercase()
        val extra = buildString {
            if (stats.tabletOnlyInput) append(" | 锁本机")
            if (stats.hostScreenMode == "turn_off") append(" | 熄屏")
            else if (stats.hostScreenMode == "screensaver") append(" | 屏保")
        }
        runOnUiThread {
            syncingRemoteSwitches = true
            binding.swTabletOnlyInput.isChecked = stats.tabletOnlyInput
            syncingRemoteSwitches = false
            updateKeyboardButtonVisibility()
            if (!allowVirtualKeyboard && (binding.keyboardAccessoryBar.visibility == View.VISIBLE || binding.builtinPcKeyboard.visibility == View.VISIBLE)) {
                hideAllVirtualKeyboards()
            }
            binding.txtPerfHud.text = String.format(
                "%.0f FPS | RTT %.1fms | DEC %.1fms | %.1f Mbps | 丢包 %.1f%% | FEC %d | %s%s",
                fps, stats.rttMs, decMs, stats.recvBitrateMbps, stats.lossPermille / 10.0, stats.fecRecovered, modeTag, extra
            )
        }
    }

    override fun onDisconnected(reason: String) {
        runOnUiThread {
            hideAllVirtualKeyboards()
            binding.txtStatusBanner.visibility = View.VISIBLE
            binding.txtStatusBanner.text = "连接中断：$reason"
            Toast.makeText(this, reason, Toast.LENGTH_LONG).show()
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        client.release()
        audioPlayer.stop()
        videoDecoder?.stop()
    }

    private fun sha256(s: String): String =
        MessageDigest.getInstance("SHA-256").digest(s.toByteArray(Charsets.UTF_8)).joinToString("") { "%02X".format(it) }
}
