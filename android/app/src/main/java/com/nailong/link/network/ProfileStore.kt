package com.nailong.link.network

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

data class EndpointEntry(val type: String, val host: String) {
    val displayLabel: String
        get() = when (type) {
            "lan" -> "局域网 $host"
            "overlay" -> "P2P组网 $host"
            "ipv6" -> "IPv6 $host"
            else -> host
        }
}

data class HostProfile(
    val id: String = UUID.randomUUID().toString(),
    val name: String,
    val certFingerprint: String,
    val controlPort: Int = 24800,
    val udpPort: Int = 24801,
    val endpoints: List<EndpointEntry>,
    val preferredPreset: String = "code",
    val pendingPin: String? = null
)

class ProfileStore(context: Context) {
    private val prefs = context.getSharedPreferences("nailong_profiles", Context.MODE_PRIVATE)

    fun listProfiles(): List<HostProfile> {
        val raw = prefs.getString("profiles_json", "[]") ?: "[]"
        return runCatching {
            val arr = JSONArray(raw)
            (0 until arr.length()).map { i -> parseProfile(arr.getJSONObject(i)) }
        }.getOrDefault(emptyList())
    }

    fun upsertProfile(profile: HostProfile) {
        val list = listProfiles().toMutableList()
        val existingIdx = list.indexOfFirst { it.id == profile.id || (it.certFingerprint.isNotEmpty() && it.certFingerprint.equals(profile.certFingerprint, ignoreCase = true)) }
        if (existingIdx >= 0) {
            list[existingIdx] = profile.copy(id = list[existingIdx].id)
        } else {
            list.add(0, profile)
        }
        saveAll(list)
    }

    fun removeProfile(id: String) {
        saveAll(listProfiles().filterNot { it.id == id })
    }

    fun clearPendingPin(id: String) {
        val list = listProfiles().map { if (it.id == id) it.copy(pendingPin = null) else it }
        saveAll(list)
    }

    fun parsePairingQr(jsonText: String): HostProfile {
        val o = JSONObject(jsonText)
        val eps = mutableListOf<EndpointEntry>()
        val arr = o.optJSONArray("endpoints")
        if (arr != null) {
            for (i in 0 until arr.length()) {
                val e = arr.getJSONObject(i)
                eps.add(EndpointEntry(e.optString("type", "lan"), e.getString("host")))
            }
        }
        return HostProfile(
            name = o.optString("name", "Windows 主机"),
            certFingerprint = o.optString("fp", ""),
            controlPort = o.optInt("port", 24800),
            udpPort = o.optInt("udp", 24801),
            endpoints = eps,
            pendingPin = o.optString("pin", "").ifEmpty { null }
        )
    }

    private fun saveAll(list: List<HostProfile>) {
        val arr = JSONArray()
        for (p in list) {
            val eps = JSONArray()
            for (e in p.endpoints) {
                eps.put(JSONObject().put("type", e.type).put("host", e.host))
            }
            arr.put(
                JSONObject()
                    .put("id", p.id)
                    .put("name", p.name)
                    .put("fp", p.certFingerprint)
                    .put("port", p.controlPort)
                    .put("udp", p.udpPort)
                    .put("preset", p.preferredPreset)
                    .put("pin", p.pendingPin ?: "")
                    .put("endpoints", eps)
            )
        }
        prefs.edit().putString("profiles_json", arr.toString()).apply()
    }

    private fun parseProfile(o: JSONObject): HostProfile {
        val eps = mutableListOf<EndpointEntry>()
        val arr = o.optJSONArray("endpoints")
        if (arr != null) {
            for (i in 0 until arr.length()) {
                val e = arr.getJSONObject(i)
                eps.add(EndpointEntry(e.optString("type", "lan"), e.optString("host")))
            }
        }
        return HostProfile(
            id = o.optString("id", UUID.randomUUID().toString()),
            name = o.optString("name", "Windows 主机"),
            certFingerprint = o.optString("fp", ""),
            controlPort = o.optInt("port", 24800),
            udpPort = o.optInt("udp", 24801),
            endpoints = eps,
            preferredPreset = o.optString("preset", "code"),
            pendingPin = o.optString("pin", "").ifEmpty { null }
        )
    }
}
