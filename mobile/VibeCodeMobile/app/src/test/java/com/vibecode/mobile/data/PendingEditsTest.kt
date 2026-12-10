package com.vibecode.mobile.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Every tap shows at once: the user's change is drawn over the PC's last word until the PC shows it too, and goes back if
 * the PC refuses. The PC's own state is never changed by any of this.
 */
class PendingEditsTest {
    private val options = ChatOptions(
        models = listOf(ModelOption("opus", "Opus 5.5", "", false), ModelOption("sonnet", "Sonnet 5.5", "", false)),
        efforts = listOf(
            EffortOption(null, "Auto", "", 0, 5), EffortOption("low", "Low", "", 1, 5), EffortOption("high", "High", "", 3, 5),
            EffortOption("max", "Max", "", 5, 5),
        ),
        model = "opus", effort = "low", mode = "default",
    )
    private val detail = ChatDetail(model = "opus", modelLabel = "Opus 5.5", effort = "low", effortLabel = "Low", mode = "default",
        modeLabel = "Ask", canInterrupt = true, canTeam = true)

    private fun chat(id: String = "c1", working: Boolean = false, pinned: Boolean = false, title: String = "Fix the build") = ChatSummary(
        id = id, title = title, provider = "claude", providerLabel = "Claude", folder = "app", cwd = "C:/app", status = if (working) "running" else "idle",
        working = working, queued = false, pinned = pinned, model = "Opus 5.5", attention = false, messages = 3, preview = "", mode = "default",
        modeLabel = "Ask", effort = "low", fast = false, canFast = false, interrupt = working, todosDone = 0, todosTotal = 0,
    )

    private fun user(text: String, images: Int = 0) = Message(kind = "user", text = text, attachments = images)
    private fun perm(id: String, status: String = "pending") = Message(kind = "perm", requestId = id, status = status, name = "Bash")

    // ---------------- settings ----------------

    @Test fun aTappedEffortShowsAtOnceWithItsName() {
        val pending = PendingEdits().withSetting("c1") { it.copy(effort = Pending(1, "high")) }
        val shown = pending.detail("c1", detail, options)
        assertEquals("high", shown.effort)
        assertEquals("High", shown.effortLabel)
        assertEquals("high", pending.options("c1", options)?.effort)
        assertEquals("the PC's own state is left as it was", "low", detail.effort)
    }

    @Test fun autoModelModeAndFastShowAtOnceToo() {
        val pending = PendingEdits().withSetting("c1") {
            it.copy(effort = Pending(1, null), model = Pending(2, "sonnet"), mode = Pending(3, "bypassPermissions"), fast = Pending(4, true))
        }
        val shown = pending.detail("c1", detail, options)
        assertNull(shown.effort)
        assertEquals("Auto", shown.effortLabel)
        assertEquals("Sonnet 5.5", shown.modelLabel)
        assertEquals("bypassPermissions", shown.mode)
        assertEquals("Bypass", shown.modeLabel)
        assertTrue(shown.fast)
        assertEquals("the chat list shows the new mode too", "Bypass", pending.summary(chat()).modeLabel)
    }

    @Test fun anotherChatIsNotTouched() {
        val pending = PendingEdits().withSetting("c1") { it.copy(effort = Pending(1, "high")) }
        assertEquals(detail, pending.detail("c2", detail, options))
    }

    @Test fun aRefusedSettingGoesBackButANewerOneStays() {
        val older = PendingEdits().withSetting("c1") { it.copy(effort = Pending(1, "high")) }
        val newer = older.withSetting("c1") { it.copy(effort = Pending(2, "max")) }
        assertEquals("the first request failing does not undo the second tap", "max", newer.without(1).detail("c1", detail, options).effort)
        assertEquals("the second failing goes back to the PC's value", "low", newer.without(2).detail("c1", detail, options).effort)
        assertTrue(newer.without(2).isEmpty)
    }

    @Test fun aSettingIsForgottenOnceThePcShowsIt() {
        val pending = PendingEdits().withSetting("c1") { it.copy(effort = Pending(1, "high"), mode = Pending(2, "plan")) }
        val afterPoll = pending.caughtUp("c1", null, detail.copy(effort = "high"), null)
        assertEquals("what the PC shows is dropped", null, afterPoll.settings["c1"]?.effort)
        assertEquals("what it does not show yet stays", "plan", afterPoll.settings["c1"]?.mode?.value)
        assertTrue(afterPoll.caughtUp("c1", options.copy(mode = "plan")).isEmpty)
    }

    @Test fun theTeamSwitchTurnsTheSwarmOffWithIt() {
        val pending = PendingEdits().withSetting("c1") { it.copy(team = Pending(1, false)) }
        val shown = pending.detail("c1", detail.copy(teamMode = true, swarmMode = true, canSwarm = true), options)
        assertFalse(shown.teamMode)
        assertFalse(shown.swarmMode)
        assertFalse(shown.canSwarm)
    }

    // ---------------- sending ----------------

    @Test fun aSentMessageShowsAtOnceWithTheWorkingRow() {
        val rows = listOf(user("hi"), Message(kind = "assistant", text = "Hello"))
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "Run the tests", 0, steer = false, queued = false, starts = true,
            seen = PendingSend.seenIn(rows, "Run the tests", 0)))
        val shown = pending.messages("c1", rows)
        assertEquals(listOf("user", "assistant", "user", "pending"), shown.map { it.kind })
        assertEquals("Run the tests", shown[2].text)
    }

    @Test fun whileTheAgentWorksItShowsAsQueued() {
        val rows = listOf(user("hi"), Message(kind = "pending"), Message(kind = "queued", text = "Then test it", ordinal = 0))
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "Then lint it", 0, steer = false, queued = true, starts = false, seen = 0))
        val shown = pending.messages("c1", rows)
        assertEquals("under the working row and the earlier queued one, where the PC puts it",
            listOf("user", "pending", "queued", "queued"), shown.map { it.kind })
        assertEquals("Then lint it", shown.last().text)
        assertEquals("a queued copy has no buttons until the PC numbers it", -1, shown.last().ordinal)
    }

    @Test fun aMessageSteeredInGoesAboveTheWorkingRow() {
        val rows = listOf(user("hi"), Message(kind = "pending"), Message(kind = "queued", text = "Then test it", ordinal = 0))
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "Use the other API", 0, steer = true, queued = false, starts = false, seen = 0))
        assertEquals(listOf("user", "user", "pending", "queued"), pending.messages("c1", rows).map { it.kind })
    }

    @Test fun aSteeredMessageSaysSo() {
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "Use the other API", 0, steer = true, queued = false, starts = false, seen = 0))
        assertTrue(pending.messages("c1", emptyList()).single().steered)
    }

    @Test fun thePcsOwnCopyReplacesItWithoutEverShowingTwo() {
        val before = listOf(user("hi"))
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "Run the tests", 0, steer = false, queued = false, starts = true,
            seen = PendingSend.seenIn(before, "Run the tests", 0)))
        val after = before + user("Run the tests") + Message(kind = "pending")
        assertEquals("the moment the PC's copy is in, only it shows", after, pending.messages("c1", after))
        assertTrue(pending.caughtUp("c1", after, null, null).sends.isEmpty())
    }

    @Test fun theSameWordsSentAgainAreToldApart() {
        val rows = listOf(user("continue"), Message(kind = "assistant", text = "Done."))
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "continue", 0, steer = false, queued = false, starts = true,
            seen = PendingSend.seenIn(rows, "continue", 0)))
        assertEquals("the earlier 'continue' is not mistaken for this one", 4, pending.messages("c1", rows).size)
        assertEquals(3, pending.messages("c1", rows + user("continue")).size)
    }

    @Test fun aVeryLongMessageThePCCappedStillMatches() {
        val long = "x".repeat(30_000)
        val pending = PendingEdits().withSend(PendingSend(1, "c1", long, 0, steer = false, queued = false, starts = false, seen = 0))
        val capped = user(long.take(24_000) + "\n… (truncated)")
        assertEquals(listOf(capped), pending.messages("c1", listOf(capped)))
    }

    @Test fun aPhotoOnItsOwnMatchesByItsImages() {
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "", 2, steer = false, queued = false, starts = false, seen = 0))
        assertEquals(2, pending.messages("c1", emptyList()).single().attachments)
        assertEquals(1, pending.messages("c1", listOf(user("", images = 2))).size)
    }

    @Test fun aFailedSendDisappears() {
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "hello", 0, steer = false, queued = false, starts = true, seen = 0))
        assertEquals(emptyList<Message>(), pending.without(1).messages("c1", emptyList()))
    }

    @Test fun thePcSayingItQueuedTurnsTheBubbleIntoAQueuedOne() {
        val pending = PendingEdits().withSend(PendingSend(1, "c1", "next", 0, steer = false, queued = false, starts = true, seen = 0))
            .mapSend(1) { it.copy(queued = true, starts = false) }
        assertEquals(listOf("queued"), pending.messages("c1", emptyList()).map { it.kind })
    }

    // ---------------- answering ----------------

    @Test fun anAnsweredCardShowsItsAnswerAtOnce() {
        val rows = listOf(perm("r1"), perm("r2"))
        val pending = PendingEdits().withDecision(PendingDecision(1, "c1", "r1", "deny"))
        assertEquals(listOf("deny", "pending"), pending.messages("c1", rows).map { it.status })
    }

    @Test fun thePcsAnswerWinsAndIsThenForgotten() {
        val pending = PendingEdits().withDecision(PendingDecision(1, "c1", "r1", "allow"))
        val resolved = listOf(perm("r1", "cancelled"))
        assertEquals("cancelled", pending.messages("c1", resolved).single().status)
        assertTrue(pending.caughtUp("c1", resolved, null, null).decisions.isEmpty())
        assertEquals("still pending on the PC: kept", 1, pending.caughtUp("c1", listOf(perm("r1")), null, null).decisions.size)
    }

    // ---------------- stopping ----------------

    @Test fun aStoppedTurnStopsShowingAsWorkingAtOnce() {
        val pending = PendingEdits().withStop(PendingStop(1, "c1"))
        assertFalse(pending.summary(chat(working = true)).working)
        assertFalse(pending.detail("c1", detail, options).canInterrupt)
        assertEquals(listOf("user"), pending.messages("c1", listOf(user("go"), Message(kind = "pending"))).map { it.kind })
        assertTrue("forgotten once the PC agrees", pending.caughtUp("c1", null, null, chat(working = false)).stops.isEmpty())
        assertEquals("kept while the PC still says working", 1, pending.caughtUp("c1", null, null, chat(working = true)).stops.size)
    }

    // ---------------- the chat list ----------------

    @Test fun pinRenameAndRemoveShowAtOnce() {
        val list = listOf(chat("c1"), chat("c2"))
        val pending = PendingEdits()
            .withChatEdit("c1") { it.copy(pinned = Pending(1, true), title = Pending(2, "Ship it")) }
            .withChatEdit("c2") { it.copy(hidden = Pending(3, true)) }
        val shown = pending.chats(list)
        assertEquals(listOf("c1"), shown.map { it.id })
        assertTrue(shown.single().pinned)
        assertEquals("Ship it", shown.single().title)
        assertEquals("a refused delete brings the chat back", 2, pending.without(3).chats(list).size)
    }

    @Test fun chatEditsAreForgottenOnceTheListShowsThem() {
        val pending = PendingEdits()
            .withChatEdit("c1") { it.copy(pinned = Pending(1, true)) }
            .withChatEdit("c2") { it.copy(hidden = Pending(2, true)) }
        assertEquals("the pin is not on the PC yet, and the deleted chat is still listed", 2,
            pending.caughtUp(listOf(chat("c1"), chat("c2"))).chats.size)
        assertTrue(pending.caughtUp(listOf(chat("c1", pinned = true))).chats.isEmpty())
    }
}
