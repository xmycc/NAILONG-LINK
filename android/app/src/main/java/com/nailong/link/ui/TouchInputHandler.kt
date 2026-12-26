package com.nailong.link.ui

import android.os.Handler
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import com.nailong.link.protocol.Protocol
import kotlin.math.abs

/**
 * Emulates desktop mouse from tablet touch gestures:
 * - Single tap -> Left Click
 * - Drag -> Left Mouse Drag
 * - Long press (480ms) -> Right Click
 * - 2-finger tap -> Right Click
 * - 2-finger vertical/horizontal drag -> Mouse Wheel Scroll
 * - 3-finger long press -> Unlock View-Only Lock / toggle menu
 */
class TouchInputHandler(
    private val sendInput: (ByteArray) -> Unit,
    private val getStreamSize: () -> Pair<Int, Int>,
    private val onThreeFingerUnlock: () -> Unit
) : View.OnTouchListener {

    @Volatile var touchEnabled: Boolean = true
    @Volatile var viewOnlyLocked: Boolean = false

    private val handler = Handler(Looper.getMainLooper())
    private var downX = 0f
    private var downY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var isDragging = false
    private var longPressFired = false
    private var multiTouchActive = false
    private var lastTwoFingerY = 0f
    private var lastTwoFingerX = 0f
    private var twoFingerMoved = false
    private var threeFingerDownTime = 0L

    private val longPressRunnable = Runnable {
        if (!isDragging && !multiTouchActive && touchEnabled && !viewOnlyLocked) {
            longPressFired = true
            val v = activeView ?: return@Runnable
            val (sw, sh) = getStreamSize()
            val pos = Protocol.mapTouchToNormalized(downX, downY, v.width.toFloat(), v.height.toFloat(), sw, sh) ?: return@Runnable
            sendInput(Protocol.buildMouseButton(2, true, pos.first, pos.second))
            sendInput(Protocol.buildMouseButton(2, false, pos.first, pos.second))
        }
    }

    private val threeFingerRunnable = Runnable {
        onThreeFingerUnlock()
    }

    private var activeView: View? = null

    override fun onTouch(v: View, event: MotionEvent): Boolean {
        activeView = v
        val (sw, sh) = getStreamSize()

        // Always allow 3-finger long press even in View-Only Lock mode to unlock!
        if (event.pointerCount >= 3) {
            when (event.actionMasked) {
                MotionEvent.ACTION_POINTER_DOWN -> {
                    handler.removeCallbacks(longPressRunnable)
                    threeFingerDownTime = System.currentTimeMillis()
                    handler.removeCallbacks(threeFingerRunnable)
                    handler.postDelayed(threeFingerRunnable, 650L)
                }
                MotionEvent.ACTION_POINTER_UP, MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    handler.removeCallbacks(threeFingerRunnable)
                }
            }
            return true
        }

        if (!touchEnabled || viewOnlyLocked) {
            return true
        }

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = event.x
                downY = event.y
                lastX = event.x
                lastY = event.y
                isDragging = false
                longPressFired = false
                multiTouchActive = false
                handler.postDelayed(longPressRunnable, 480L)
                Protocol.mapTouchToNormalized(downX, downY, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                    sendInput(Protocol.buildMouseMove(it.first, it.second))
                }
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                handler.removeCallbacks(longPressRunnable)
                if (isDragging) {
                    Protocol.mapTouchToNormalized(lastX, lastY, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                        sendInput(Protocol.buildMouseButton(1, false, it.first, it.second))
                    }
                    isDragging = false
                }
                if (event.pointerCount == 2) {
                    multiTouchActive = true
                    twoFingerMoved = false
                    lastTwoFingerX = (event.getX(0) + event.getX(1)) / 2f
                    lastTwoFingerY = (event.getY(0) + event.getY(1)) / 2f
                }
            }

            MotionEvent.ACTION_MOVE -> {
                if (multiTouchActive && event.pointerCount == 2) {
                    val cx = (event.getX(0) + event.getX(1)) / 2f
                    val cy = (event.getY(0) + event.getY(1)) / 2f
                    val dy = cy - lastTwoFingerY
                    val dx = cx - lastTwoFingerX
                    if (abs(dy) > 4f || abs(dx) > 4f) {
                        twoFingerMoved = true
                        val wheelY = (dy * 3.5f).toInt()
                        val wheelX = (-dx * 3.5f).toInt()
                        val pos = Protocol.mapTouchToNormalized(cx, cy, v.width.toFloat(), v.height.toFloat(), sw, sh)
                        if (pos != null && (wheelY != 0 || wheelX != 0)) {
                            sendInput(Protocol.buildMouseWheel(wheelX, wheelY, pos.first, pos.second))
                        }
                        lastTwoFingerX = cx
                        lastTwoFingerY = cy
                    }
                } else if (!multiTouchActive && !longPressFired) {
                    val moved = abs(event.x - downX) > 14f || abs(event.y - downY) > 14f
                    if (!isDragging && moved) {
                        handler.removeCallbacks(longPressRunnable)
                        isDragging = true
                        Protocol.mapTouchToNormalized(downX, downY, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                            sendInput(Protocol.buildMouseButton(1, true, it.first, it.second))
                        }
                    }
                    if (isDragging) {
                        lastX = event.x
                        lastY = event.y
                        Protocol.mapTouchToNormalized(event.x, event.y, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                            sendInput(Protocol.buildMouseMove(it.first, it.second))
                        }
                    }
                }
            }

            MotionEvent.ACTION_POINTER_UP -> {
                handler.removeCallbacks(threeFingerRunnable)
                if (multiTouchActive && !twoFingerMoved && event.pointerCount == 2) {
                    val pos = Protocol.mapTouchToNormalized(lastTwoFingerX, lastTwoFingerY, v.width.toFloat(), v.height.toFloat(), sw, sh)
                    if (pos != null) {
                        sendInput(Protocol.buildMouseButton(2, true, pos.first, pos.second))
                        sendInput(Protocol.buildMouseButton(2, false, pos.first, pos.second))
                    }
                }
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                handler.removeCallbacks(longPressRunnable)
                handler.removeCallbacks(threeFingerRunnable)
                if (isDragging) {
                    Protocol.mapTouchToNormalized(event.x, event.y, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                        sendInput(Protocol.buildMouseButton(1, false, it.first, it.second))
                    }
                } else if (!multiTouchActive && !longPressFired && event.actionMasked == MotionEvent.ACTION_UP) {
                    Protocol.mapTouchToNormalized(downX, downY, v.width.toFloat(), v.height.toFloat(), sw, sh)?.let {
                        sendInput(Protocol.buildMouseButton(1, true, it.first, it.second))
                        sendInput(Protocol.buildMouseButton(1, false, it.first, it.second))
                    }
                }
                isDragging = false
                multiTouchActive = false
                longPressFired = false
            }
        }
        return true
    }
}
