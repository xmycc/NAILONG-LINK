package com.nailong.link.network

import android.os.Build
import android.util.Base64
import com.nailong.link.crypto.DeviceIdentity
import com.nailong.link.crypto.UdpCipher
import com.nailong.link.protocol.FecReassembler
import com.nailong.link.protocol.Protocol
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.io.DataInputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

class NailongClient(
    private val identity: DeviceIdentity,
    private val profile: HostProfile,
    private val listener: Listener
) {
    interface Listener {
        fun onConnecting(endpointLabel: String)
        fun onConnected(
            serverName: String,
            width: Int,
            height: Int,
            codec: String,
            preset: String,
            audioEnabled: Boolean,
            hostScreenMode: String,
            tabletOnlyInput: Boolean,
            allowVirtualKeyboard: Boolean
        )
        fun onVideoFrame(data: ByteArray, frameSeq: Long, captureTsUs: Long, isKeyframe: Boolean, isH264: Boolean)
        fun onAudioFrame(opusBytes: ByteArray, frameSeq: Long)
        fun onCrispFrame(pngBytes: ByteArray, frameSeq: Long, width: Int, height: Int)
        fun onRemoteClipboard(text: String)
        fun onStatsUpdated(stats: StatsSnapshot)
        fun onDisconnected(reason: String)
    }

    data class StatsSnapshot(
        val rttMs: Double,
        val recvBitrateMbps: Double,
        val lossPermille: Double,
        val fecRecovered: Long,
        val encoderName: String,
        val isIdlePowerSave: Boolean,
        val activeWidth: Int,
        val activeHeight: Int,
        val activePreset: String,
        val crispCount: Long,
        val hostScreenMode: String,
        val tabletOnlyInput: Boolean,
        val allowVirtualKeyboard: Boolean
    )

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val connected = AtomicBoolean(false)
    private val writeLock = Any()

    private var sslSocket: SSLSocket? = null
    private var outStream: OutputStream? = null
    private var udpSocket: DatagramSocket? = null
    private var udpCipher: UdpCipher? = null
    private var remoteUdpAddr: InetSocketAddress? = null
    private var sessionId: String = ""
    private var reassembler: FecReassembler? = null
    private var mainJob: Job? = null

    private val rxBytesWin = AtomicLong(0)
    private val lastAutoIdrMs = AtomicLong(0L)
    @Volatile private var lastRttMs = 0.0
    @Volatile private var serverEncoderName = ""
    @Volatile private var serverIdle = false
    @Volatile private var serverW = 2560
    @Volatile private var serverH = 1600
    @Volatile private var serverPreset = "code"
    @Volatile private var serverCrispCount = 0L
    @Volatile private var serverHostScreenMode = "none"
    @Volatile private var serverTabletOnlyInput = false
    @Volatile private var serverAllowVirtualKeyboard = true

    var rxFpsProvider: () -> Double = { 0.0 }
    var decodeMsProvider: () -> Double = { 0.0 }

    fun connect() {
        disconnect(silent = true)
        mainJob = scope.launch {
            try {
                listener.onConnecting("正在探测最快线路...")
                val best = EndpointProber.selectBestEndpoint(profile.endpoints, profile.controlPort)
                    ?: throw IllegalStateException("所有候选地址均无法连接，请检查电脑端服务、防火墙或 VPN 分流")

                listener.onConnecting("正在安全握手: ${best.endpoint.displayLabel}")
                val ssl = createPinnedSslSocket(best.endpoint.host, profile.controlPort, profile.certFingerprint)
                sslSocket = ssl
                val dis = DataInputStream(ssl.inputStream)
                val out = ssl.outputStream
                outStream = out

                // 1. Read SERVER_CHALLENGE
                val chFrame = Protocol.readControlFrame(dis)
                    ?: throw IllegalStateException("服务器提前断开")
                if (chFrame.type != Protocol.MSG_SERVER_CHALLENGE)
                    throw IllegalStateException("协议握手异常")
                val ch = JSONObject(String(chFrame.payload, Charsets.UTF_8))
                val nonceBytes = Base64.decode(ch.getString("nonceB64"), Base64.NO_WRAP)

                // 2. Send HELLO_AUTH signed with client ECDSA P-256 key
                val sigB64 = identity.signNonce(nonceBytes)
                val hello = JSONObject()
                    .put("deviceId", identity.deviceId)
                    .put("deviceName", "${Build.MANUFACTURER} ${Build.MODEL}")
                    .put("pubKeySpkiB64", identity.pubKeySpkiB64)
                    .put("pin", profile.pendingPin ?: "")
                    .put("signatureB64", sigB64)
                    .put("nonceB64", ch.getString("nonceB64"))
                sendControl(Protocol.MSG_HELLO_AUTH, hello.toString().toByteArray(Charsets.UTF_8))

                // 3. Read AUTH_RESULT
                val authFrame = Protocol.readControlFrame(dis)
                    ?: throw IllegalStateException("鉴权响应中断")
                if (authFrame.type != Protocol.MSG_AUTH_RESULT)
                    throw IllegalStateException("鉴权响应类型错误")
                val ar = JSONObject(String(authFrame.payload, Charsets.UTF_8))
                if (!ar.optBoolean("ok", false)) {
                    throw IllegalStateException(ar.optString("reason", "未授权连接"))
                }

                sessionId = ar.getString("sessionId")
                val udpPort = ar.optInt("udpPort", profile.udpPort)
                val udpKey = Base64.decode(ar.getString("udpKeyB64"), Base64.NO_WRAP)
                val udpSalt = Base64.decode(ar.getString("udpSaltB64"), Base64.NO_WRAP)
                serverW = ar.optInt("activeWidth", 2560)
                serverH = ar.optInt("activeHeight", 1600)
                serverPreset = ar.optString("preset", "code")
                val codec = ar.optString("codec", "hevc")
                val audioOn = ar.optBoolean("audioEnabled", true)
                val srvName = ar.optString("serverName", profile.name)
                serverHostScreenMode = ar.optString("hostScreenMode", "none")
                serverTabletOnlyInput = ar.optBoolean("tabletOnlyInput", false)
                serverAllowVirtualKeyboard = ar.optBoolean("allowVirtualKeyboard", true)

                udpCipher = UdpCipher(udpKey, udpSalt)
                remoteUdpAddr = InetSocketAddress(best.endpoint.host, udpPort)
                udpSocket = DatagramSocket().apply {
                    receiveBufferSize = 4 * 1024 * 1024
                    sendBufferSize = 512 * 1024
                    soTimeout = 1000
                }

                reassembler = FecReassembler(
                    maxPendingFrames = 4,
                    onFrameComplete = { data, frameSeq, tsUs, isKey, isH264 ->
                        listener.onVideoFrame(data, frameSeq, tsUs, isKey, isH264)
                    },
                    onFrameDropped = { _ ->
                        val nowMs = System.currentTimeMillis()
                        val prev = lastAutoIdrMs.get()
                        if (nowMs - prev >= 400L && lastAutoIdrMs.compareAndSet(prev, nowMs)) {
                            requestKeyframe("frame_dropped")
                        }
                    }
                )

                connected.set(true)
                listener.onConnected(
                    srvName, serverW, serverH, codec, serverPreset, audioOn,
                    serverHostScreenMode, serverTabletOnlyInput, serverAllowVirtualKeyboard
                )

                // Launch UDP receive loop, Keepalive/Punch loop, Ping/Stats loop
                val udpJob = launch { udpReceiveLoop() }
                val keepaliveJob = launch { keepaliveLoop() }
                val pingJob = launch { pingAndStatsLoop() }

                // TCP Control receive loop
                while (isActive && connected.get()) {
                    val frame = Protocol.readControlFrame(dis) ?: break
                    handleControlFrame(frame)
                }

                udpJob.cancel()
                keepaliveJob.cancel()
                pingJob.cancel()
                if (connected.getAndSet(false)) {
                    listener.onDisconnected("连接已断开")
                }
            } catch (e: Throwable) {
                connected.set(false)
                listener.onDisconnected(e.message ?: "连接失败")
            } finally {
                closeSockets()
            }
        }
    }

    fun sendInput(binaryEvent: ByteArray) {
        if (!connected.get()) return
        scope.launch { sendControl(Protocol.MSG_INPUT_EVENT, binaryEvent) }
    }

    fun sendClipboard(text: String) {
        if (!connected.get() || text.isEmpty()) return
        scope.launch { sendControl(Protocol.MSG_CLIPBOARD_SYNC, text.toByteArray(Charsets.UTF_8)) }
    }

    fun sendConfigChange(json: JSONObject) {
        if (!connected.get()) return
        scope.launch { sendControl(Protocol.MSG_CONFIG_CHANGE, json.toString().toByteArray(Charsets.UTF_8)) }
    }

    fun requestKeyframe(reason: String = "manual") {
        if (!connected.get()) return
        scope.launch {
            sendControl(Protocol.MSG_KEYFRAME_REQ, JSONObject().put("reason", reason).toString().toByteArray(Charsets.UTF_8))
        }
    }

    fun disconnect(silent: Boolean = false) {
        val wasConnected = connected.getAndSet(false)
        if (wasConnected) {
            runCatching {
                val msg = JSONObject().put("reason", "client_close").toString().toByteArray(Charsets.UTF_8)
                sendControl(Protocol.MSG_DISCONNECT, msg)
            }
        }
        mainJob?.cancel()
        mainJob = null
        closeSockets()
        if (wasConnected && !silent) listener.onDisconnected("已主动断开")
    }

    fun release() {
        disconnect(silent = true)
        scope.cancel()
    }

    private fun closeSockets() {
        runCatching { udpSocket?.close() }
        udpSocket = null
        runCatching { sslSocket?.close() }
        sslSocket = null
        outStream = null
        reassembler?.reset()
    }

    private fun sendControl(type: Byte, payload: ByteArray) {
        val o = outStream ?: return
        synchronized(writeLock) {
            runCatching { Protocol.writeControlFrame(o, type, payload) }
        }
    }

    private fun handleControlFrame(frame: Protocol.ControlFrame) {
        when (frame.type) {
            Protocol.MSG_PONG -> {
                if (frame.payload.size >= 8) {
                    val sentUs = ByteBuffer.wrap(frame.payload, 0, 8).order(ByteOrder.BIG_ENDIAN).long
                    val nowUs = System.nanoTime() / 1000L
                    val rtt = (nowUs - sentUs) / 1000.0
                    if (rtt in 0.0..5000.0) lastRttMs = rtt
                }
            }
            Protocol.MSG_CLIPBOARD_SYNC -> {
                val text = String(frame.payload, Charsets.UTF_8)
                if (text.isNotEmpty()) listener.onRemoteClipboard(text)
            }
            Protocol.MSG_STATIC_CRISP_FRAME -> {
                if (frame.payload.size >= 12) {
                    val bb = ByteBuffer.wrap(frame.payload).order(ByteOrder.BIG_ENDIAN)
                    val seq = bb.int.toLong() and 0xFFFFFFFFL
                    val w = bb.short.toInt() and 0xFFFF
                    val h = bb.short.toInt() and 0xFFFF
                    val pngLen = bb.int
                    if (pngLen > 0 && frame.payload.size >= 12 + pngLen) {
                        val png = frame.payload.copyOfRange(12, 12 + pngLen)
                        listener.onCrispFrame(png, seq, w, h)
                    }
                }
            }
            Protocol.MSG_SERVER_STATS -> {
                runCatching {
                    val s = JSONObject(String(frame.payload, Charsets.UTF_8))
                    serverEncoderName = s.optString("encoderName", "")
                    serverIdle = s.optBoolean("isIdlePowerSave", false)
                    serverCrispCount = s.optLong("crispCount", 0L)
                    serverW = s.optInt("activeWidth", serverW)
                    serverH = s.optInt("activeHeight", serverH)
                    serverPreset = s.optString("preset", serverPreset)
                    serverHostScreenMode = s.optString("hostScreenMode", serverHostScreenMode)
                    serverTabletOnlyInput = s.optBoolean("tabletOnlyInput", serverTabletOnlyInput)
                    serverAllowVirtualKeyboard = s.optBoolean("allowVirtualKeyboard", serverAllowVirtualKeyboard)
                }
            }
            Protocol.MSG_DISCONNECT -> {
                if (connected.getAndSet(false)) {
                    val reason = runCatching {
                        JSONObject(String(frame.payload, Charsets.UTF_8)).optString("reason", "电脑端已断开")
                    }.getOrDefault("电脑端已断开")
                    listener.onDisconnected(reason)
                }
            }
        }
    }

    private fun udpReceiveLoop() {
        val buf = ByteArray(2048)
        val pkt = DatagramPacket(buf, buf.size)
        val cipher = udpCipher ?: return
        val sock = udpSocket ?: return
        val reasm = reassembler ?: return

        while (connected.get()) {
            try {
                sock.receive(pkt)
                rxBytesWin.addAndGet(pkt.length.toLong())
                val plain = cipher.decrypt(pkt.data, pkt.length) ?: continue
                val hdr = Protocol.readUdpHeader(plain)
                if (hdr.payloadLen < 0 || Protocol.UDP_PLAIN_HEADER_SIZE + hdr.payloadLen > plain.size) continue
                val payload = plain.copyOfRange(
                    Protocol.UDP_PLAIN_HEADER_SIZE,
                    Protocol.UDP_PLAIN_HEADER_SIZE + hdr.payloadLen
                )
                when (hdr.mediaType) {
                    Protocol.MEDIA_VIDEO, Protocol.MEDIA_VIDEO_FEC -> reasm.pushPacket(hdr, payload)
                    Protocol.MEDIA_AUDIO_OPUS -> listener.onAudioFrame(payload, hdr.frameSeq)
                }
            } catch (_: Throwable) {
                if (!connected.get()) break
            }
        }
    }

    private suspend fun keepaliveLoop() {
        val cipher = udpCipher ?: return
        val sock = udpSocket ?: return
        val addr = remoteUdpAddr ?: return
        val sidBytes = sessionId.toByteArray(Charsets.UTF_8)
        val plain = ByteArray(Protocol.UDP_PLAIN_HEADER_SIZE + sidBytes.size)
        while (connected.get()) {
            Protocol.writeUdpHeader(
                plain, Protocol.MEDIA_KEEPALIVE, 0, 0, 1, 0, 0L,
                System.nanoTime() / 1000L, sidBytes.size
            )
            System.arraycopy(sidBytes, 0, plain, Protocol.UDP_PLAIN_HEADER_SIZE, sidBytes.size)
            val enc = cipher.encrypt(plain)
            runCatching { sock.send(DatagramPacket(enc, enc.size, addr)) }
            delay(1500L)
        }
    }

    private suspend fun pingAndStatsLoop() {
        val pingBuf = ByteArray(16)
        var lastTotal = 0L
        var lastDropped = 0L
        while (connected.get()) {
            val nowUs = System.nanoTime() / 1000L
            ByteBuffer.wrap(pingBuf).order(ByteOrder.BIG_ENDIAN).putLong(nowUs).putLong(0L)
            sendControl(Protocol.MSG_PING, pingBuf)

            delay(500L)

            val bytes = rxBytesWin.getAndSet(0L)
            val mbps = (bytes * 8.0) / 0.5 / 1_000_000.0
            val reasm = reassembler
            val rxFrames = reasm?.receivedFrames ?: 0L
            val drpFrames = reasm?.droppedFrames ?: 0L
            val dRx = rxFrames - lastTotal
            val dDrp = drpFrames - lastDropped
            lastTotal = rxFrames
            lastDropped = drpFrames
            val denom = (dRx + dDrp).coerceAtLeast(1L)
            val lossPermille = (dDrp * 1000.0) / denom.toDouble()

            val fb = JSONObject()
                .put("rxFps", rxFpsProvider())
                .put("decodeMs", decodeMsProvider())
                .put("lossPermille", lossPermille)
                .put("jitterMs", 0.0)
                .put("recvBitrateKbps", mbps * 1000.0)
                .put("rttMs", lastRttMs)
            sendControl(Protocol.MSG_STATS_FEEDBACK, fb.toString().toByteArray(Charsets.UTF_8))

            listener.onStatsUpdated(
                StatsSnapshot(
                    rttMs = lastRttMs,
                    recvBitrateMbps = mbps,
                    lossPermille = lossPermille,
                    fecRecovered = reasm?.fecRecoveredCount ?: 0L,
                    encoderName = serverEncoderName,
                    isIdlePowerSave = serverIdle,
                    activeWidth = serverW,
                    activeHeight = serverH,
                    activePreset = serverPreset,
                    crispCount = serverCrispCount,
                    hostScreenMode = serverHostScreenMode,
                    tabletOnlyInput = serverTabletOnlyInput,
                    allowVirtualKeyboard = serverAllowVirtualKeyboard
                )
            )
        }
    }

    private fun createPinnedSslSocket(host: String, port: Int, expectedFpHex: String): SSLSocket {
        val tm = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {}
            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                if (expectedFpHex.isEmpty()) return // Manual entry before first pin
                val leaf = chain.firstOrNull() ?: throw CertificateException("No server cert")
                val actualFp = DeviceIdentity.sha256Hex(leaf.encoded)
                if (!actualFp.equals(expectedFpHex, ignoreCase = true)) {
                    throw CertificateException("主机证书指纹不匹配，可能存在中间人风险！")
                }
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }
        val ctx = SSLContext.getInstance("TLS")
        ctx.init(null, arrayOf(tm), SecureRandom())
        val sock = ctx.socketFactory.createSocket() as SSLSocket
        sock.enabledProtocols = sock.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
        sock.connect(InetSocketAddress(host, port), 4000)
        sock.tcpNoDelay = true
        sock.startHandshake()
        return sock
    }
}
