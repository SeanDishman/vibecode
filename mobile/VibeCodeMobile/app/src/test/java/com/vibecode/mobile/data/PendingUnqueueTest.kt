package com.vibecode.mobile.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * "Cancel" and "Send now" on a queued message: the card leaves the queue the moment it is tapped, comes back if the PC
 * refuses, and steps aside once the PC's own transcript no longer has it.
 */
class PendingUnqueueTest {
    private fun queued(text: String, ordinal: Int) = Message(kind = "queued", text = text, ordinal = ordinal)
    private fun user(text: String) = Message(kind = "user", text = text)

    private val pc = listOf(user("fix the build"), queued("then run the tests", 0), queued("and push", 1))

    @Test fun aCancelledCardGoesAtOnce() {
        val pending = PendingEdits().withUnqueue(PendingUnqueue(1, "c1", "then run the tests", 0, seen = 1))
        val shown = pending.messages("c1", pc)
        assertEquals(listOf("fix the build", "and push"), shown.map { it.text })
        assertEquals("the PC's own transcript is left as it was", 3, pc.size)
    }

    @Test fun aRefusalBringsTheCardBack() {
        val pending = PendingEdits().withUnqueue(PendingUnqueue(7, "c1", "and push", 1, seen = 1)).without(7)
        assertTrue(pending.isEmpty)
        assertEquals(pc, pending.messages("c1", pc))
    }

    @Test fun itStepsAsideOnceThePcDropsIt() {
        val pending = PendingEdits().withUnqueue(PendingUnqueue(1, "c1", "then run the tests", 0, seen = 1))
        // The PC took it out of its queue and renumbered the rest.
        val after = listOf(user("fix the build"), queued("and push", 0))
        assertEquals(after, pending.messages("c1", after))
        assertTrue(pending.caughtUp("c1", after, null, null).isEmpty)
        assertEquals("not before the PC shows it", 1, pending.caughtUp("c1", pc, null, null).unqueued.size)
    }

    @Test fun twoIdenticalQueuedMessagesAreToldApart() {
        val twice = listOf(queued("continue", 0), queued("continue", 1))
        val pending = PendingEdits().withUnqueue(PendingUnqueue(1, "c1", "continue", 1, seen = 2))
        assertEquals("only the tapped one goes", listOf(0), pending.messages("c1", twice).map { it.ordinal })
        // Once the PC shows one "continue" fewer, the other one is drawn as the PC has it.
        val once = listOf(queued("continue", 0))
        assertEquals(once, pending.messages("c1", once))
        assertTrue(pending.caughtUp("c1", once, null, null).isEmpty)
    }

    @Test fun anotherChatIsNotTouched() {
        val pending = PendingEdits().withUnqueue(PendingUnqueue(1, "c1", "and push", 1, seen = 1))
        assertEquals(pc, pending.messages("c2", pc))
    }
}
