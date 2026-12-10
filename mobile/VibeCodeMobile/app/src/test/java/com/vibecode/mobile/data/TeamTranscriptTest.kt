package com.vibecode.mobile.data

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

/** A team or swarm on the PC shown as one conversation, and the PC's own logins offered for a new chat. */
class TeamTranscriptTest {
    @Test fun membersInterleaveInThePcsArrivalOrderAndNameTheirAgent() {
        val merged = mergeTeamTranscript(listOf(
            "Nova" to listOf(Message("user", "build it", seq = 1), Message("assistant", "layout done", seq = 5)),
            "Pixel" to listOf(Message("assistant", "api done", seq = 3)),
        ))
        assertEquals(listOf("build it", "api done", "layout done"), merged.map { it.text })
        assertEquals(listOf("Nova", "Pixel", "Nova"), merged.map { it.speaker })
    }

    @Test fun historyComesFirstByWhenItWasWrittenThenLiveRows() {
        val merged = mergeTeamTranscript(listOf(
            "Nova" to listOf(Message("assistant", "live", seq = 2), Message("assistant", "old", seq = 90, at = 2_000)),
            "Pixel" to listOf(Message("assistant", "older", seq = 91, at = 1_000)),
        ))
        assertEquals(listOf("older", "old", "live"), merged.map { it.text })
    }

    @Test fun aPcThatSendsNoOrderKeepsEachMembersRowsTogether() {
        val merged = mergeTeamTranscript(listOf(
            "Nova" to listOf(Message("assistant", "a"), Message("assistant", "b")),
            "Pixel" to listOf(Message("assistant", "c")),
        ))
        assertEquals(listOf("a", "b", "c"), merged.map { it.text })
    }

    @Test fun rowsCarryTheirOrderFromTheWire() {
        val row = Message.from(JSONObject("""{"k":"assistant","t":"hi","seq":41,"at":1700000000000}"""))
        assertEquals(41L, row.seq)
        assertEquals(1_700_000_000_000L, row.at)
        assertEquals(0L, Message.from(JSONObject("""{"k":"assistant","t":"hi"}""")).seq)
    }

    @Test fun thePcsLoginsArriveWithTheirDefaultAndUsableAccounts() {
        val list = FolderList.from(JSONObject("""{
            "folders":[],"defaultProvider":"claude",
            "providers":[{"id":"claude","label":"Claude Code","detail":"2 accounts","usable":true},
                         {"id":"meta","label":"Meta AI","detail":"No account added","usable":false}],
            "accounts":[{"provider":"claude","id":"a","label":"Work","detail":"Max","usable":true,"default":false},
                        {"provider":"claude","id":"b","label":"Home","detail":"Pro","usable":true,"default":true},
                        {"provider":"claude","id":"c","label":"Old","detail":"","usable":false,"default":false}]}"""))
        assertEquals(listOf("claude", "meta"), list.providers.map { it.id })
        assertFalse(list.providers[1].usable)
        assertEquals("b", list.defaultAccount("claude")?.id)
        assertNull(list.defaultAccount("meta"))
    }

    @Test fun theTeamSwitchesArriveInTheChatDetail() {
        val detail = ChatDetail.from(JSONObject("""{"teamMode":true,"canTeam":true,"swarmMode":false,"canSwarm":true,"swarmCount":3}"""))
        assertTrue(detail.teamMode && detail.canTeam && detail.canSwarm)
        assertFalse(detail.swarmMode)
        assertEquals(3, detail.swarmCount)
        assertFalse(ChatDetail.from(JSONObject("{}")).canTeam)
    }
}
