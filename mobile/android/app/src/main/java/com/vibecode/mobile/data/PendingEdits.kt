package com.vibecode.mobile.data

/**
 * What the user just did that the PC has not confirmed yet, laid over the PC's last word so that every tap shows at once.
 *
 * The app used to draw only what the PC sent back. Every request goes phone, server, PC and back, so a tapped effort level,
 * a sent message or an answered permission sat unchanged for a second or more, and changing a setting took two of those
 * trips (the change, then reloading the options). Now the tap shows immediately; the PC's own state is kept exactly as it
 * arrived (the transcript is updated by position, so nothing local may be mixed into it), and this layer is drawn on top.
 *
 * Every overlay checks the PC's state itself and steps aside as soon as the PC shows the same thing, so the screen never
 * shows the change twice. The view model removes an entry when its request fails (the tap is rolled back and the reason
 * shown) and a short while after it succeeds (by then the PC has shown it, or the PC's word is what should be drawn).
 */
data class PendingEdits(
    val settings: Map<String, PendingSettings> = emptyMap(),
    val sends: List<PendingSend> = emptyList(),
    val decisions: List<PendingDecision> = emptyList(),
    val stops: List<PendingStop> = emptyList(),
    val chats: Map<String, PendingChatEdit> = emptyMap(),
    val unqueued: List<PendingUnqueue> = emptyList(),
) {
    val isEmpty: Boolean get() = settings.isEmpty() && sends.isEmpty() && decisions.isEmpty() && stops.isEmpty() && chats.isEmpty() &&
        unqueued.isEmpty()

    // ---------------- recording a change ----------------

    fun withSetting(chatId: String, change: (PendingSettings) -> PendingSettings): PendingEdits =
        copy(settings = settings + (chatId to change(settings[chatId] ?: PendingSettings())))

    fun withSend(send: PendingSend): PendingEdits = copy(sends = sends + send)

    fun mapSend(id: Long, change: (PendingSend) -> PendingSend): PendingEdits =
        copy(sends = sends.map { if (it.id == id) change(it) else it })

    fun withDecision(decision: PendingDecision): PendingEdits =
        copy(decisions = decisions.filterNot { it.requestId == decision.requestId } + decision)

    fun withStop(stop: PendingStop): PendingEdits = copy(stops = stops.filterNot { it.chatId == stop.chatId } + stop)

    fun withChatEdit(chatId: String, change: (PendingChatEdit) -> PendingChatEdit): PendingEdits =
        copy(chats = chats + (chatId to change(chats[chatId] ?: PendingChatEdit())))

    fun withUnqueue(unqueue: PendingUnqueue): PendingEdits = copy(unqueued = unqueued + unqueue)

    /** Drop the change with this id, wherever it is: its request failed, or its time is up. A newer change to the same
     *  thing has its own id and stays. */
    fun without(id: Long): PendingEdits = copy(
        settings = settings.mapValues { (_, s) -> s.without(id) }.filterValues { !it.isEmpty },
        sends = sends.filterNot { it.id == id },
        decisions = decisions.filterNot { it.id == id },
        stops = stops.filterNot { it.id == id },
        chats = chats.mapValues { (_, c) -> c.without(id) }.filterValues { !it.isEmpty },
        unqueued = unqueued.filterNot { it.id == id },
    )

    // ---------------- drawing it ----------------

    /** The open chat's pills: model, effort, mode and the switches as the user just set them. */
    fun detail(chatId: String, detail: ChatDetail, options: ChatOptions?): ChatDetail {
        val pending = settings[chatId] ?: return stopped(chatId, detail)
        var d = detail
        pending.model?.let { m -> d = d.copy(model = m.value, modelLabel = modelLabel(options, m.value)) }
        pending.effort?.let { e -> d = d.copy(effort = e.value, effortLabel = effortLabel(options, e.value)) }
        pending.mode?.let { m -> d = d.copy(mode = m.value, modeLabel = modeLabel(m.value)) }
        pending.fast?.let { f -> d = d.copy(fast = f.value) }
        pending.team?.let { t -> d = d.copy(teamMode = t.value, swarmMode = d.swarmMode && t.value, canSwarm = t.value && d.canTeam) }
        pending.swarm?.let { s -> d = d.copy(swarmMode = s.value) }
        return stopped(chatId, d)
    }

    private fun stopped(chatId: String, detail: ChatDetail): ChatDetail =
        if (stops.any { it.chatId == chatId }) detail.copy(canInterrupt = false) else detail

    fun options(chatId: String, options: ChatOptions?): ChatOptions? {
        val pending = settings[chatId] ?: return options
        var o = options ?: return null
        pending.model?.let { o = o.copy(model = it.value) }
        pending.effort?.let { o = o.copy(effort = it.value) }
        pending.mode?.let { o = o.copy(mode = it.value) }
        pending.fast?.let { o = o.copy(fast = it.value) }
        return o
    }

    /** One chat as the list and the title bar show it. */
    fun summary(chat: ChatSummary): ChatSummary {
        var c = chat
        settings[chat.id]?.let { s ->
            s.mode?.let { c = c.copy(mode = it.value, modeLabel = modeLabel(it.value)) }
            s.effort?.let { c = c.copy(effort = it.value) }
            s.fast?.let { c = c.copy(fast = it.value) }
        }
        chats[chat.id]?.let { e ->
            e.pinned?.let { c = c.copy(pinned = it.value) }
            e.title?.let { c = c.copy(title = it.value) }
        }
        if (stops.any { it.chatId == chat.id }) c = c.copy(working = false, interrupt = false)
        return c
    }

    /** The chat list: a chat being archived or deleted has already gone. */
    fun chats(list: List<ChatSummary>): List<ChatSummary> =
        if (chats.isEmpty() && settings.isEmpty() && stops.isEmpty()) list
        else list.filterNot { chats[it.id]?.hidden != null }.map(::summary)

    /**
     * The open chat's transcript: answered cards show their answer, a stopped turn loses its "working" row, and a message
     * just sent appears at the end - as the user's bubble, or as a queued one when the agent is busy. A sent message steps
     * aside the moment the PC's own copy is in the transcript.
     */
    fun messages(chatId: String, messages: List<Message>): List<Message> {
        val sent = sends.filter { it.chatId == chatId && !it.confirmedBy(messages) }
        val answered = decisions.filter { it.chatId == chatId }
        val stopping = stops.any { it.chatId == chatId }
        val leaving = unqueued.filter { it.chatId == chatId && !it.confirmedBy(messages) }
        if (sent.isEmpty() && answered.isEmpty() && !stopping && leaving.isEmpty()) return messages
        var rows = messages
        // A queued message cancelled or sent now: its card goes at once (a sent one returns as a bubble from the PC).
        if (leaving.isNotEmpty()) rows = rows.toMutableList().apply {
            for (u in leaving) {
                val at = indexOfFirst { it.kind == "queued" && it.text == u.text && it.ordinal == u.ordinal }
                    .takeIf { it >= 0 } ?: indexOfFirst { it.kind == "queued" && it.text == u.text }
                if (at >= 0) removeAt(at)
            }
        }
        if (answered.isNotEmpty()) rows = rows.map { row ->
            val decision = answered.lastOrNull { it.requestId == row.requestId }
            if (row.kind == "perm" && row.status == "pending" && decision != null) row.copy(status = decision.status) else row
        }
        if (stopping) rows = rows.filterNot { it.kind == "pending" }
        if (sent.isNotEmpty()) {
            // The PC pins its transcript's tail: the "working" row directly under the newest thing said, then the queued
            // prompts. A message sent straight in goes above that tail, a queued one at the very end, as the PC puts them.
            val working = rows.filter { it.kind == "pending" }
            val queued = rows.filter { it.kind == "queued" }
            val (later, now) = sent.partition { it.queued }
            val orb = if (working.isNotEmpty()) working
                else if (now.any { it.starts } && !stopping) listOf(Message(kind = "pending", quiet = true)) else emptyList()
            rows = rows.filterNot { it.kind == "pending" || it.kind == "queued" } + now.flatMap { it.rows() } + orb +
                queued + later.flatMap { it.rows() }
        }
        return rows
    }

    // ---------------- forgetting what the PC has caught up with ----------------

    /** The PC's word on one chat arrived: anything it already shows is no longer pending. Only tidies up - every overlay
     *  above checks for itself, so nothing waits on this. */
    fun caughtUp(chatId: String, messages: List<Message>?, detail: ChatDetail?, chat: ChatSummary?): PendingEdits {
        var next = this
        settings[chatId]?.let { s ->
            val left = s.confirmedBy(detail)
            next = next.copy(settings = if (left.isEmpty) next.settings - chatId else next.settings + (chatId to left))
        }
        if (messages != null) {
            next = next.copy(
                sends = next.sends.filterNot { it.chatId == chatId && it.confirmedBy(messages) },
                decisions = next.decisions.filterNot { d ->
                    d.chatId == chatId && messages.none { it.kind == "perm" && it.requestId == d.requestId && it.status == "pending" }
                },
                unqueued = next.unqueued.filterNot { it.chatId == chatId && it.confirmedBy(messages) },
            )
        }
        if (chat != null && !chat.working) next = next.copy(stops = next.stops.filterNot { it.chatId == chatId })
        return next
    }

    fun caughtUp(chatId: String, options: ChatOptions): PendingEdits {
        val s = settings[chatId] ?: return this
        val left = s.confirmedBy(options)
        return copy(settings = if (left.isEmpty) settings - chatId else settings + (chatId to left))
    }

    fun caughtUp(list: List<ChatSummary>): PendingEdits {
        if (chats.isEmpty()) return this
        val byId = list.associateBy { it.id }
        val left = chats.mapValues { (id, edit) -> edit.confirmedBy(byId[id]) }.filterValues { !it.isEmpty }
        return copy(chats = left)
    }

    companion object {
        /** The permission modes' names, as the composer's menu shows them. */
        fun modeLabel(mode: String): String = when (mode) {
            "auto" -> "Auto"
            "default" -> "Ask"
            "plan" -> "Plan"
            "acceptEdits" -> "Accept edits"
            "bypassPermissions" -> "Bypass"
            else -> mode
        }

        private fun modelLabel(options: ChatOptions?, model: String?): String =
            options?.models?.firstOrNull { it.value == model }?.label ?: model.orEmpty()

        private fun effortLabel(options: ChatOptions?, effort: String?): String =
            options?.efforts?.firstOrNull { it.value == effort }?.label ?: effort ?: "Auto"
    }
}

/** One change, numbered so that failing or expiring it never removes a newer change to the same thing. */
data class Pending<T>(val id: Long, val value: T)

/** A chat's session settings as the user set them, field by field. */
data class PendingSettings(
    val model: Pending<String?>? = null,
    val effort: Pending<String?>? = null,
    val mode: Pending<String>? = null,
    val fast: Pending<Boolean>? = null,
    val team: Pending<Boolean>? = null,
    val swarm: Pending<Boolean>? = null,
) {
    val isEmpty: Boolean get() = model == null && effort == null && mode == null && fast == null && team == null && swarm == null

    fun without(id: Long) = PendingSettings(
        model?.takeIf { it.id != id }, effort?.takeIf { it.id != id }, mode?.takeIf { it.id != id },
        fast?.takeIf { it.id != id }, team?.takeIf { it.id != id }, swarm?.takeIf { it.id != id },
    )

    /** What is left once the PC's pills show the same values. */
    fun confirmedBy(detail: ChatDetail?): PendingSettings {
        if (detail == null) return this
        return PendingSettings(
            model?.takeIf { it.value != detail.model }, effort?.takeIf { it.value != detail.effort },
            mode?.takeIf { it.value != detail.mode }, fast?.takeIf { it.value != detail.fast },
            team?.takeIf { it.value != detail.teamMode }, swarm?.takeIf { it.value != detail.swarmMode },
        )
    }

    fun confirmedBy(options: ChatOptions): PendingSettings = PendingSettings(
        model?.takeIf { it.value != options.model }, effort?.takeIf { it.value != options.effort },
        mode?.takeIf { it.value != options.mode }, fast?.takeIf { it.value != options.fast }, team, swarm,
    )
}

/**
 * A message the user sent that the PC's transcript does not show yet.
 * @param seen how many rows with this same text (and images) the PC's transcript already held when it was sent, so the
 *   same words sent twice are told apart.
 * @param queued it waits for the running turn to finish, so it shows as a queued message.
 * @param starts it starts a turn, so the "working" row shows under it at once.
 */
data class PendingSend(
    val id: Long,
    val chatId: String,
    val text: String,
    val images: Int,
    val steer: Boolean,
    val queued: Boolean,
    val starts: Boolean,
    val seen: Int,
) {
    fun confirmedBy(messages: List<Message>): Boolean = matches(messages) > seen

    fun matches(messages: List<Message>): Int = messages.count { it.kind in PromptKinds && sameMessage(it) }

    private fun sameMessage(row: Message): Boolean {
        // Compared on a trimmed prefix: the PC caps a very long message and marks the cut, so the whole text never matches.
        val mine = text.trim()
        if (mine.isEmpty()) return row.text.isBlank() && row.attachments == images
        return row.text.trim().take(MatchChars) == mine.take(MatchChars)
    }

    fun rows(): List<Message> =
        if (queued) listOf(Message(kind = "queued", text = text))
        else listOf(Message(kind = "user", text = text, attachments = images, steered = steer))

    companion object {
        val PromptKinds = setOf("user", "queued")
        const val MatchChars = 200

        /** How many rows already match a message about to be sent, so its own copy can be told apart later. */
        fun seenIn(messages: List<Message>, text: String, images: Int): Int =
            PendingSend(0, "", text, images, steer = false, queued = false, starts = false, seen = 0).matches(messages)
    }
}

/** A permission, question or plan the user answered: its card shows the answer ("allow" or "deny") at once. */
data class PendingDecision(val id: Long, val chatId: String, val requestId: String, val status: String)

/** A turn the user stopped: it stops showing as working at once. */
data class PendingStop(val id: Long, val chatId: String)

/**
 * A queued message the user cancelled or sent now. Either way it leaves the queue, so its card goes at once.
 * @param ordinal its place in the PC's queue when tapped, to pick the right card when two say the same thing.
 * @param seen how many queued rows said the same thing when it was tapped. The PC has caught up once it shows fewer.
 */
data class PendingUnqueue(val id: Long, val chatId: String, val text: String, val ordinal: Int, val seen: Int) {
    fun confirmedBy(messages: List<Message>): Boolean = messages.count { it.kind == "queued" && it.text == text } < seen
}

/** Pin, rename, and archive or delete (which hides the chat) on one chat. */
data class PendingChatEdit(
    val pinned: Pending<Boolean>? = null,
    val title: Pending<String>? = null,
    val hidden: Pending<Boolean>? = null,
) {
    val isEmpty: Boolean get() = pinned == null && title == null && hidden == null

    fun without(id: Long) = PendingChatEdit(pinned?.takeIf { it.id != id }, title?.takeIf { it.id != id }, hidden?.takeIf { it.id != id })

    fun confirmedBy(chat: ChatSummary?): PendingChatEdit = PendingChatEdit(
        pinned?.takeIf { chat != null && it.value != chat.pinned },
        title?.takeIf { chat != null && it.value != chat.title },
        hidden?.takeIf { chat != null },
    )
}
