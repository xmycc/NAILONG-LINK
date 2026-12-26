package com.nailong.link.network

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.withContext
import java.net.InetSocketAddress
import java.net.Socket

/**
 * Probes LAN, P2P Overlay (EasyTier/Tailscale), and IPv6 candidate endpoints in parallel
 * and returns the best reachable route (preferring LAN when latency is close).
 */
object EndpointProber {
    data class ProbeResult(val endpoint: EndpointEntry, val connectMs: Long)

    suspend fun selectBestEndpoint(endpoints: List<EndpointEntry>, port: Int, timeoutMs: Int = 1500): ProbeResult? =
        withContext(Dispatchers.IO) {
            if (endpoints.isEmpty()) return@withContext null
            val results = endpoints.map { ep ->
                async {
                    val start = System.currentTimeMillis()
                    val ok = runCatching {
                        Socket().use { s ->
                            s.connect(InetSocketAddress(ep.host, port), timeoutMs)
                        }
                        true
                    }.getOrDefault(false)
                    if (ok) ProbeResult(ep, System.currentTimeMillis() - start) else null
                }
            }.awaitAll().filterNotNull()

            results.minByOrNull { r ->
                val priorityBias = when (r.endpoint.type) {
                    "lan" -> 0L
                    "overlay" -> 15L
                    "ipv6" -> 10L
                    else -> 20L
                }
                r.connectMs + priorityBias
            }
        }
}
