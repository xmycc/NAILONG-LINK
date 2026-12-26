package com.nailong.link.ui

import android.content.Context
import android.util.AttributeSet
import android.view.KeyEvent
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputConnectionWrapper
import androidx.appcompat.widget.AppCompatEditText
import com.nailong.link.protocol.Protocol

/**
 * Pure helper mapping ASCII characters to Windows Virtual-Key codes so sticky
 * Ctrl/Alt/Win modifiers combined with Android soft keyboard letters emit real Windows hotkeys.
 */
object VirtualKeyboardHelper {
    const val MOD_CTRL = 1
    const val MOD_SHIFT = 2
    const val MOD_ALT = 4
    const val MOD_WIN = 8

    fun mapCharWithModifiersToVk(ch: Char): Int? = when (ch) {
        in 'a'..'z' -> ch.uppercaseChar().code
        in 'A'..'Z' -> ch.code
        in '0'..'9' -> ch.code
        ' ' -> 0x20
        '\n', '\r' -> 0x0D
        '\t' -> 0x09
        '-' -> 0xBD
        '=' -> 0xBB
        '[' -> 0xDB
        ']' -> 0xDD
        '\\' -> 0xDC
        ';' -> 0xBA
        '\'' -> 0xDE
        ',' -> 0xBC
        '.' -> 0xBE
        '/' -> 0xBF
        '`' -> 0xC0
        else -> null
    }

    fun mapAndroidKeyCodeToVk(keyCode: Int): Int? = when (keyCode) {
        KeyEvent.KEYCODE_DEL -> 0x08
        KeyEvent.KEYCODE_FORWARD_DEL -> 0x2E
        KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER -> 0x0D
        KeyEvent.KEYCODE_TAB -> 0x09
        KeyEvent.KEYCODE_ESCAPE -> 0x1B
        KeyEvent.KEYCODE_SPACE -> 0x20
        KeyEvent.KEYCODE_DPAD_LEFT -> 0x25
        KeyEvent.KEYCODE_DPAD_UP -> 0x26
        KeyEvent.KEYCODE_DPAD_RIGHT -> 0x27
        KeyEvent.KEYCODE_DPAD_DOWN -> 0x28
        KeyEvent.KEYCODE_MOVE_HOME -> 0x24
        KeyEvent.KEYCODE_MOVE_END -> 0x23
        KeyEvent.KEYCODE_PAGE_UP -> 0x21
        KeyEvent.KEYCODE_PAGE_DOWN -> 0x22
        in KeyEvent.KEYCODE_A..KeyEvent.KEYCODE_Z -> 0x41 + (keyCode - KeyEvent.KEYCODE_A)
        in KeyEvent.KEYCODE_0..KeyEvent.KEYCODE_9 -> 0x30 + (keyCode - KeyEvent.KEYCODE_0)
        in KeyEvent.KEYCODE_F1..KeyEvent.KEYCODE_F12 -> 0x70 + (keyCode - KeyEvent.KEYCODE_F1)
        else -> null
    }
}

/**
 * Custom transparent EditText whose InputConnection forwards Huawei/Android IME committed text,
 * Backspace (even on empty buffer!), Enter, Arrow keys, and sticky Ctrl/Alt/Shift/Win combos
 * cleanly without breaking Chinese Pinyin composition.
 */
class PcKeyboardInputView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = androidx.appcompat.R.attr.editTextStyle
) : AppCompatEditText(context, attrs, defStyleAttr) {

    var sendInput: ((ByteArray) -> Unit)? = null
    var getActiveModifiers: (() -> Int)? = null
    var onModifiersConsumed: (() -> Unit)? = null

    init {
        isFocusable = true
        isFocusableInTouchMode = true
        isSingleLine = false
        imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN
    }

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection? {
        val base = super.onCreateInputConnection(outAttrs) ?: return null
        outAttrs.imeOptions = outAttrs.imeOptions or EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN
        return object : InputConnectionWrapper(base, true) {
            override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
                val s = text?.toString() ?: ""
                if (s.isNotEmpty()) {
                    val mods = getActiveModifiers?.invoke() ?: 0
                    val hasChordMod = (mods and (VirtualKeyboardHelper.MOD_CTRL or VirtualKeyboardHelper.MOD_ALT or VirtualKeyboardHelper.MOD_WIN)) != 0
                    if (hasChordMod && s.length == 1) {
                        val vk = VirtualKeyboardHelper.mapCharWithModifiersToVk(s[0])
                        if (vk != null) {
                            sendInput?.invoke(Protocol.buildKeyCombo(mods, vk, 2))
                            onModifiersConsumed?.invoke()
                            return true
                        }
                    }
                    if ((mods and VirtualKeyboardHelper.MOD_SHIFT) != 0 && s.length == 1) {
                        val vk = VirtualKeyboardHelper.mapCharWithModifiersToVk(s[0])
                        if (vk != null) {
                            sendInput?.invoke(Protocol.buildKeyCombo(mods, vk, 2))
                            onModifiersConsumed?.invoke()
                            return true
                        }
                    }
                    sendInput?.invoke(Protocol.buildUnicodeText(s))
                    if (mods != 0) onModifiersConsumed?.invoke()
                    // Do NOT mutate buffer during IME composing; keep EditText empty after commit.
                    return true
                }
                return super.commitText(text, newCursorPosition)
            }

            override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
                if (beforeLength > 0) {
                    val mods = getActiveModifiers?.invoke() ?: 0
                    repeat(beforeLength.coerceAtMost(8)) {
                        sendInput?.invoke(Protocol.buildKeyCombo(mods, 0x08, 2))
                    }
                    if (mods != 0) onModifiersConsumed?.invoke()
                    return true
                }
                if (afterLength > 0) {
                    repeat(afterLength.coerceAtMost(8)) {
                        sendInput?.invoke(Protocol.buildKeyCombo(0, 0x2E, 2))
                    }
                    return true
                }
                return super.deleteSurroundingText(beforeLength, afterLength)
            }

            override fun deleteSurroundingTextInCodePoints(beforeLength: Int, afterLength: Int): Boolean {
                return deleteSurroundingText(beforeLength, afterLength)
            }

            override fun performEditorAction(editorAction: Int): Boolean {
                val mods = getActiveModifiers?.invoke() ?: 0
                sendInput?.invoke(Protocol.buildKeyCombo(mods, 0x0D, 2))
                if (mods != 0) onModifiersConsumed?.invoke()
                return true
            }

            override fun sendKeyEvent(event: KeyEvent): Boolean {
                if (event.action == KeyEvent.ACTION_DOWN) {
                    val vk = VirtualKeyboardHelper.mapAndroidKeyCodeToVk(event.keyCode)
                    if (vk != null) {
                        val mods = getActiveModifiers?.invoke() ?: 0
                        sendInput?.invoke(Protocol.buildKeyCombo(mods, vk, 2))
                        if (mods != 0) onModifiersConsumed?.invoke()
                        return true
                    }
                }
                return super.sendKeyEvent(event)
            }
        }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent?): Boolean {
        val vk = VirtualKeyboardHelper.mapAndroidKeyCodeToVk(keyCode)
        if (vk != null) {
            val mods = getActiveModifiers?.invoke() ?: 0
            sendInput?.invoke(Protocol.buildKeyCombo(mods, vk, 2))
            if (mods != 0) onModifiersConsumed?.invoke()
            return true
        }
        return super.onKeyDown(keyCode, event)
    }
}
