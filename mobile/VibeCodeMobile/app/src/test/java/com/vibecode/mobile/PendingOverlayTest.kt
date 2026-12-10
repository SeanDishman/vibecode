package com.vibecode.mobile

import com.vibecode.mobile.data.ChatDetail
import com.vibecode.mobile.data.Message
import com.vibecode.mobile.data.Pending
import com.vibecode.mobile.data.PendingEdits
import com.vibecode.mobile.data.PendingSend
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test

/** The view model's glue: what the screens draw is the PC's state with the user's unconfirmed taps over it. */
class PendingOverlayTest {
    private val raw = UiState(
        screen = Screen.Chat("c1"),
        messages = listOf(Message(kind = "user", text = "hi")),
        detail = ChatDetail(effort = "low", effortLabel = "Low"),
    )
    private val pending = PendingEdits()
        .withSetting("c1") { it.copy(effort = Pending(1, "max")) }
        .withSend(PendingSend(2, "c1", "Run the tests", 0, steer = false, queued = false, starts = true, seen = 0))

    @Test fun theOpenChatShowsTheTapsAtOnce() {
        val drawn = raw.withPending(pending)
        assertEquals("max", drawn.detail.effort)
        assertEquals(listOf("hi", "Run the tests", ""), drawn.messages.map { it.text })
        assertEquals("the PC's own state is not changed", "low", raw.detail.effort)
    }

    @Test fun aTeamScreenUsesItsHostChat() {
        val drawn = raw.copy(screen = Screen.Team("t1", hostId = "c1")).withPending(pending)
        assertEquals("max", drawn.detail.effort)
    }

    @Test fun anotherScreenLeavesTheTranscriptAlone() {
        val drawn = raw.copy(screen = Screen.Chats).withPending(pending)
        assertEquals(raw.messages, drawn.messages)
        assertEquals("low", drawn.detail.effort)
    }

    @Test fun nothingPendingDrawsThePcsStateAsItIs() {
        assertSame(raw, raw.withPending(PendingEdits()))
    }
}
