package com.nailong.link.ui

import android.app.AlertDialog
import android.content.Intent
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import com.nailong.link.crypto.DeviceIdentity
import com.nailong.link.databinding.ActivityHomeBinding
import com.nailong.link.network.EndpointEntry
import com.nailong.link.network.HostProfile
import com.nailong.link.network.ProfileStore

class HomeActivity : AppCompatActivity() {
    private lateinit var binding: ActivityHomeBinding
    private lateinit var store: ProfileStore
    private lateinit var identity: DeviceIdentity

    private val qrLauncher = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { res ->
        if (res.resultCode == RESULT_OK) {
            val raw = res.data?.getStringExtra("qr_text") ?: return@registerForActivityResult
            runCatching {
                val profile = store.parsePairingQr(raw)
                store.upsertProfile(profile)
                renderProfiles()
                Toast.makeText(this, "已识别 ${profile.name}，正在连接...", Toast.LENGTH_SHORT).show()
                launchStream(profile)
            }.onFailure {
                Toast.makeText(this, "二维码格式无效，请扫描电脑端 NAILONG LINK 配对码", Toast.LENGTH_LONG).show()
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityHomeBinding.inflate(layoutInflater)
        setContentView(binding.root)

        store = ProfileStore(this)
        identity = DeviceIdentity(this)
        binding.txtIdentityInfo.text = "本机设备指纹：${identity.fingerprintHex.take(24)}...  |  HarmonyOS 4.2 硬件低延迟解码已就绪"

        binding.btnScanQr.setOnClickListener {
            qrLauncher.launch(Intent(this, QrScanActivity::class.java))
        }
        binding.btnAddManual.setOnClickListener { showManualDialog() }
    }

    override fun onResume() {
        super.onResume()
        renderProfiles()
    }

    private fun renderProfiles() {
        val list = store.listProfiles()
        binding.profilesContainer.removeAllViews()
        binding.txtEmpty.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE

        for (p in list) {
            val card = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(40, 28, 32, 28)
                background = GradientDrawable().apply {
                    setColor(Color.parseColor("#1B2030"))
                    setStroke(2, Color.parseColor("#2A3248"))
                    cornerRadius = 22f
                }
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply { bottomMargin = 20 }
                setOnClickListener { launchStream(p) }
            }

            val info = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
            info.addView(TextView(this).apply {
                text = p.name
                textSize = 18f
                setTextColor(Color.parseColor("#F2F4F8"))
                setTypeface(typeface, android.graphics.Typeface.BOLD)
            })
            info.addView(TextView(this).apply {
                text = p.endpoints.joinToString("  ·  ") { it.displayLabel }.ifEmpty { "无地址" }
                textSize = 12.5f
                setTextColor(Color.parseColor("#9AA4B8"))
                setPadding(0, 8, 0, 0)
            })

            val connectBtn = Button(this).apply {
                text = "连接"
                setTextColor(Color.parseColor("#12141A"))
                setBackgroundColor(Color.parseColor("#F5C518"))
                setOnClickListener { launchStream(p) }
            }
            val delBtn = Button(this).apply {
                text = "删除"
                setTextColor(Color.parseColor("#FF9E9E"))
                setBackgroundColor(Color.TRANSPARENT)
                setOnClickListener {
                    store.removeProfile(p.id)
                    renderProfiles()
                }
            }

            card.addView(info)
            card.addView(delBtn)
            card.addView(connectBtn)
            binding.profilesContainer.addView(card)
        }
    }

    private fun showManualDialog() {
        val box = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(48, 24, 48, 8)
        }
        val nameIn = EditText(this).apply { hint = "备注名称（如：我的台式机）" }
        val hostIn = EditText(this).apply { hint = "主机 IP 或 IPv6（如 192.168.1.10 或 10.144.144.1）" }
        val portIn = EditText(this).apply { hint = "控制端口（默认 24800）"; setText("24800") }
        val pinIn = EditText(this).apply { hint = "6 位配对码（首次绑定必填）" }
        box.addView(nameIn); box.addView(hostIn); box.addView(portIn); box.addView(pinIn)

        AlertDialog.Builder(this)
            .setTitle("手动添加电脑档案")
            .setView(box)
            .setPositiveButton("保存并连接") { _, _ ->
                val host = hostIn.text.toString().trim()
                if (host.isEmpty()) {
                    Toast.makeText(this, "请输入 IP 地址", Toast.LENGTH_SHORT).show()
                    return@setPositiveButton
                }
                val port = portIn.text.toString().toIntOrNull() ?: 24800
                val profile = HostProfile(
                    name = nameIn.text.toString().trim().ifEmpty { host },
                    certFingerprint = "",
                    controlPort = port,
                    udpPort = port + 1,
                    endpoints = listOf(EndpointEntry(if (host.contains(':')) "ipv6" else "lan", host)),
                    pendingPin = pinIn.text.toString().trim().ifEmpty { null }
                )
                store.upsertProfile(profile)
                renderProfiles()
                launchStream(profile)
            }
            .setNegativeButton("取消", null)
            .show()
    }

    private fun launchStream(profile: HostProfile) {
        val intent = Intent(this, StreamActivity::class.java).apply {
            putExtra("profile_id", profile.id)
        }
        startActivity(intent)
    }
}
