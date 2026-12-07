"use strict";

/**
 * Per-tenant Recall page: history search / embeddings / reranker / memory-search settings, live status
 * of the recall stack, history deletion with the dependent-memory choice, and the review of quarantined
 * memories (bulk keep / delete).
 */
function tenantRecallPage() {
    return {
        get tenantId() { return Alpine.store("router").tenantId; },
        get base() { return `/api/tenants/${encodeURIComponent(this.tenantId)}/recall`; },

        // ── Settings ─────────────────────────────────────────────
        settings: null,
        form: null,
        saving: false,
        notices: [],
        settingsError: "",

        // ── Reranker (Bridge-wide) ───────────────────────────────
        reranker: null,
        rerankerBusy: false,

        // ── Embeddings GPU (Bridge-wide) ─────────────────────────
        embeddingsGpu: null,
        embeddingsGpuBusy: false,

        // ── Status ───────────────────────────────────────────────
        status: null,
        connected: true,
        statusTimer: null,
        backfillRunning: false,
        sourceBackfill: null,
        sourceBackfillTimer: null,
        sourceBackfillPollFailures: 0,

        // ── Off-machine evaluation copies to delete (D3) ─────────
        offsite: { password: "", busy: "" },

        // ── Delete history ───────────────────────────────────────
        channels: [],
        purge: { channelId: "", time: "all", from: "", olderThan: "", dependentMemories: "review" },
        preview: null,
        previewState: recallPurge.newState(),
        previewError: "",
        previewing: false,
        showPurgeModal: false,
        purging: false,

        // ── Needs review ─────────────────────────────────────────
        quarantine: [],
        quarantineTotal: 0,
        quarantineNext: 0,
        reviewPageSize: 200,
        reviewProgress: "",
        selected: {},
        expanded: {},
        reviewBusy: false,
        showBulkDeleteModal: false,

        // ── Working memory ("On Emma's mind") ────────────────────
        workingMemory: null,
        workingMemoryError: "",
        clearingWorkingMemory: false,

        // ── Memory index ("What Emma knows about") ───────────────
        memoryIndex: null,
        memoryIndexError: "",

        async init() {
            await Promise.all([this.loadSettings(), this.loadStatus(), this.loadChannels(), this.loadQuarantine(), this.pollSourceBackfill(), this.loadWorkingMemory(), this.loadMemoryIndex()]);
            this.statusTimer = setInterval(() => { this.loadStatus(); this.loadWorkingMemory(); }, 5000);
            await this.refreshPreview();
        },

        destroy() {
            if (this.statusTimer) clearInterval(this.statusTimer);
            this.stopSourceBackfillPolling();
        },

        // ── Working memory ───────────────────────────────────────
        workingMemoryBase() {
            return `/api/tenants/${encodeURIComponent(this.tenantId)}/working-memory`;
        },

        async loadWorkingMemory() {
            try {
                this.workingMemory = await api.get(this.workingMemoryBase());
                this.workingMemoryError = "";
            } catch (e) {
                this.workingMemoryError = "Working memory unavailable: " + e.message;
            }
        },

        workingMemoryAge(t) {
            const minutes = Math.max(0, Math.round((Date.now() - new Date(t.touchedAt).getTime()) / 60000));
            const age = minutes < 60 ? `${minutes}m` : minutes < 1440 ? `${Math.floor(minutes / 60)}h` : `${Math.floor(minutes / 1440)}d`;
            return `touched ${age} ago`;
        },

        workingMemoryUpdatedText() {
            const wm = this.workingMemory;
            return wm && wm.updatedAt ? `version ${wm.version} · ${new Date(wm.updatedAt).toLocaleString()}` : "";
        },

        async clearWorkingMemory() {
            if (!(await Alpine.store("confirm").ask({ title: "Clear working memory", message: "Delete everything on Emma's mind? The next turns rebuild it from new conversation.", confirmText: "Clear" }))) {
                return;
            }
            this.clearingWorkingMemory = true;
            try {
                await api.post(`${this.workingMemoryBase()}/clear`);
                Alpine.store("toast").success("Working memory cleared");
                await this.loadWorkingMemory();
            } catch (e) {
                Alpine.store("toast").error(e.message);
            }
            this.clearingWorkingMemory = false;
        },

        // ── Memory index (read-only; rebuilt by the nightly memory_index step, so loaded once) ──
        async loadMemoryIndex() {
            try {
                this.memoryIndex = await api.get(`/api/tenants/${encodeURIComponent(this.tenantId)}/memories/index`);
                this.memoryIndexError = "";
            } catch (e) {
                this.memoryIndexError = "Memory index unavailable: " + e.message;
            }
        },

        memoryIndexBuiltText() {
            const mi = this.memoryIndex;
            if (!mi || !mi.builtAt) return "";
            const n = mi.memoryCount;
            return `built ${new Date(mi.builtAt).toLocaleString()}, from ${n} ${n === 1 ? "memory" : "memories"}`;
        },

        // ── Settings ─────────────────────────────────────────────
        async loadSettings() {
            try {
                this.settings = await api.get(`${this.base}/settings`);
                this.form = { ...this.settings };
                this.settingsError = "";
            } catch (e) {
                this.settingsError = e.message;
            }
        },

        isOverridden(name) {
            return (this.settings?.overridden || []).includes(name);
        },

        changedPatch() {
            const patch = {};
            for (const key of [
                "historyEnabled", "historySearchMode", "historyDenseEnabled", "memorySearchMode",
                "rerankHistoryTopN", "rerankHistoryMaxDocChars", "rerankMemoryTopN", "rerankMemoryMaxDocChars", "rerankTimeoutMs",
            ]) {
                let value = this.form[key];
                if (typeof this.settings[key] === "number") value = Number(value);
                if (value !== this.settings[key]) patch[key] = value;
            }
            return patch;
        },

        get dirty() {
            return this.form && this.settings && Object.keys(this.changedPatch()).length > 0;
        },

        async saveSettings(reset = false) {
            this.saving = true;
            this.notices = [];
            try {
                const body = reset ? { resetToDefaults: true } : this.changedPatch();
                const result = await api.put(`${this.base}/settings`, body);
                this.settings = result.settings;
                this.form = { ...result.settings };
                this.notices = result.notices || [];
                this.settingsError = "";
                Alpine.store("toast").success(reset ? "Recall settings reset to defaults" : "Recall settings saved");
                await this.loadStatus();
            } catch (e) {
                this.settingsError = e.body?.errors?.join(" ") || e.message;
                Alpine.store("toast").error("Not saved: " + this.settingsError);
            }
            this.saving = false;
        },

        async setReranker(enabled) {
            this.rerankerBusy = true;
            try {
                this.reranker = await api.put("/api/recall/reranker", { enabled });
                Alpine.store("toast").success(enabled
                    ? "Reranker switched on; the sidecar is starting (see Status)"
                    : "Reranker switched off");
            } catch (e) {
                Alpine.store("toast").error("Reranker: " + e.message);
            }
            this.rerankerBusy = false;
            setTimeout(() => this.loadStatus(), 1500);
        },

        async setEmbeddingsGpu(enabled) {
            this.embeddingsGpuBusy = true;
            try {
                this.embeddingsGpu = await api.put("/api/recall/embeddings-gpu", { enabled });
                Alpine.store("toast").success(enabled
                    ? "Embeddings will run on the GPU; the sidecar is being recreated (see below)"
                    : "Embeddings will run on the CPU; the sidecar is being recreated (see below)");
            } catch (e) {
                Alpine.store("toast").error("Embeddings GPU: " + e.message);
            }
            this.embeddingsGpuBusy = false;
            setTimeout(() => this.loadEmbeddingsGpu(), 1500);
        },

        async loadEmbeddingsGpu() {
            try {
                this.embeddingsGpu = await api.get("/api/recall/embeddings-gpu");
            } catch {
                // keep the last known view; the next refresh tries again
            }
        },

        embeddingsGpuBadge() {
            const state = this.embeddingsGpu?.sidecar?.state;
            return state === "running" ? "bg-success"
                : state === "failed" ? "bg-danger"
                : state === "starting" ? "bg-warning text-dark"
                : "bg-secondary";
        },

        embeddingsPlacement() {
            const view = this.embeddingsGpu;
            if (!view?.mode) return "not running";
            const where = view.mode === "gpu" ? "GPU" : "CPU";
            return view.processor ? `${where} container, model: ${view.processor}` : `${where} container, model not loaded right now`;
        },

        // ── Status ───────────────────────────────────────────────
        async loadStatus() {
            this.loadEmbeddingsGpu();
            try {
                const data = await api.get(`${this.base}/status`);
                this.status = data?.agent || null;
                this.reranker = data?.reranker || this.reranker;
                this.connected = true;
                this.backfillRunning = this.status?.eventBackfill?.running || false;
            } catch (e) {
                this.connected = false;
                this.reranker = e.body?.reranker || this.reranker;
            }
        },

        percent(part, total) {
            return total > 0 ? Math.round((100 * part) / total) : 0;
        },

        get pendingOffsite() { return this.status?.pendingOffsiteDeletions || []; },

        /** The owner deleted the package from SafeExchange: record it (Bridge password again). */
        async acknowledgeOffsite(version) {
            this.offsite.busy = version;
            try {
                await api.post(`/api/tenants/${encodeURIComponent(this.tenantId)}/eval/frozen/${encodeURIComponent(version)}/offsite-deleted`, { password: this.offsite.password });
                Alpine.store("toast").success(`Recorded: the off-machine copy of ${version} is deleted`);
                this.offsite.password = "";
                await this.loadStatus();
            } catch (e) {
                Alpine.store("toast").error("Not recorded: " + e.message);
            }
            this.offsite.busy = "";
        },

        formatDateTime(ts) {
            return ts ? new Date(ts).toLocaleString() : "—";
        },

        sidecarBadge() {
            const state = this.reranker?.sidecar?.state;
            return state === "running" ? "bg-success"
                : state === "failed" ? "bg-danger"
                : state === "starting" ? "bg-warning text-dark"
                : "bg-secondary";
        },

        async runBackfill() {
            if (!(await Alpine.store("confirm").ask({ title: "Event backfill", message: "Run the event backfill now? Recall and history deletions pause while it runs (usually seconds).", confirmText: "Run backfill" }))) return;
            this.backfillRunning = true;
            try {
                const r = await api.post(`/api/tenants/${encodeURIComponent(this.tenantId)}/history/event-backfill`);
                Alpine.store("toast").success(`Event backfill: ${r.inserted} of ${r.scanned} messages received an event (${r.elapsedMs} ms)`);
            } catch (e) {
                Alpine.store("toast").error("Event backfill failed: " + e.message);
            }
            await this.loadStatus();
        },

        sourceBackfillBase() {
            return `/api/tenants/${encodeURIComponent(this.tenantId)}/memories/source-backfill`;
        },

        get sourceBackfillRunning() {
            return this.sourceBackfill?.state === "running";
        },

        get sourceBackfillPercent() {
            const s = this.sourceBackfill;
            return s && s.total > 0 ? Math.min(100, Math.round((s.checked / s.total) * 100)) : 0;
        },

        get sourceBackfillText() {
            const s = this.sourceBackfill;
            if (s?.state === "running") return `Checked ${s.checked} of ${s.total} · ${s.matched} matched`;
            if (s?.state === "completed") {
                const when = s.finishedAt ? new Date(s.finishedAt).toLocaleString() : "";
                return `Last run ${when}: ${s.matched} of ${s.total} memories without sources got an inferred source (${Math.round(s.elapsedMs / 1000)} s)`;
            }
            if (s?.state === "failed") return `Last run failed: ${s.error === "cancelled" ? "the agent was shut down" : (s.error || "unknown error")}`;
            return "Find the likely source message of memories stored before sources were recorded (one-time; marked as inferred).";
        },

        stopSourceBackfillPolling() {
            if (this.sourceBackfillTimer) clearInterval(this.sourceBackfillTimer);
            this.sourceBackfillTimer = null;
        },

        applySourceBackfill(status) {
            const wasRunning = this.sourceBackfillRunning;
            this.sourceBackfill = status;
            if (status.state === "running") {
                if (!this.sourceBackfillTimer) this.sourceBackfillTimer = setInterval(() => this.pollSourceBackfill(), 2000);
                return;
            }
            this.stopSourceBackfillPolling();
            if (wasRunning) {
                if (status.state === "completed") Alpine.store("toast").success(this.sourceBackfillText);
                else Alpine.store("toast").error("Memory source backfill failed: " + (status.error || "unknown error"));
            }
        },

        async pollSourceBackfill() {
            try {
                this.applySourceBackfill(await api.get(this.sourceBackfillBase()));
                this.sourceBackfillPollFailures = 0;
            } catch {
                // Transient (agent restarting): the next tick retries; give up after ~30 s so a gone agent
                // or tenant does not keep a 2 s loop alive.
                if (++this.sourceBackfillPollFailures >= 15) this.stopSourceBackfillPolling();
            }
        },

        async runSourceBackfill() {
            if (!(await Alpine.store("confirm").ask({ title: "Memory sources", message: "Search the history for the likely source of every memory that has none? This can take a few minutes and keeps running if you leave this page; matches are stored as inferred sources.", confirmText: "Find sources" }))) return;
            try {
                this.applySourceBackfill(await api.post(this.sourceBackfillBase()));
            } catch (e) {
                Alpine.store("toast").error("Memory source backfill failed to start: " + e.message);
            }
        },

        // ── Delete history ───────────────────────────────────────
        async loadChannels() {
            try {
                const data = await api.get(`/api/tenants/${encodeURIComponent(this.tenantId)}/channels`);
                this.channels = Array.isArray(data) ? data : [];
            } catch {
                this.channels = [];
            }
        },

        purgeScope() {
            return {
                channelId: this.purge.channelId || null,
                from: this.purge.time === "between" ? this.purge.from : null,
                olderThan: this.purge.time === "all" ? null : this.purge.olderThan,
            };
        },

        purgeScopeError() {
            if (this.purge.time !== "all" && !this.purge.olderThan) return "Choose the end date.";
            if (this.purge.time === "between" && !this.purge.from) return "Choose the start date.";
            if (this.purge.time === "between" && new Date(this.purge.from) >= new Date(this.purge.olderThan)) {
                return "The start date must be before the end date.";
            }
            return "";
        },

        async refreshPreview() {
            this.preview = null;
            recallPurge.reset(this.previewState);
            this.previewError = this.purgeScopeError();
            if (this.previewError) {
                this.previewing = false;
                return;
            }
            this.previewing = true;
            try {
                const result = await recallPurge.startPreview(this.previewState, this.tenantId, this.purgeScope(), this.purge.dependentMemories);
                if (result.stale) return;
                this.preview = result.preview;
            } catch (e) {
                this.previewError = e.message;
            }
            this.previewing = false;
        },

        get confirmation() {
            return recallPurge.confirmation(this.preview, this.purge.dependentMemories);
        },

        get previewRange() {
            return recallPurge.range(this.preview);
        },

        async confirmPurge() {
            const invalid = this.purgeScopeError();
            if (invalid) {
                Alpine.store("toast").error(invalid);
                return;
            }
            this.purging = true;
            try {
                const resp = await recallPurge.run(this.previewState, this.tenantId, this.purgeScope(), this.purge.dependentMemories);
                Alpine.store("toast").success(resp?.message ?? "History deleted");
                this.showPurgeModal = false;
                await Promise.all([this.loadChannels(), this.loadQuarantine(), this.loadStatus()]);
                await this.refreshPreview();
            } catch (e) {
                Alpine.store("toast").error("Delete failed: " + e.message);
                if (e.stale || e.status === 409) {
                    this.showPurgeModal = false;
                    await this.refreshPreview();
                }
            }
            this.purging = false;
        },

        prettyName(id) { return prettifyChannelId(id); },

        // ── Needs review ─────────────────────────────────────────
        async loadQuarantine(more = false) {
            const offset = more ? this.quarantineNext : 0;
            try {
                const data = await api.get(`${this.base}/quarantine?offset=${offset}&limit=${this.reviewPageSize}`);
                const items = data?.items || [];
                if (more) {
                    const have = new Set(this.quarantine.map((q) => q.memory.memoryId));
                    this.quarantine = this.quarantine.concat(items.filter((q) => !have.has(q.memory.memoryId)));
                } else {
                    this.quarantine = items;
                }
                this.quarantineTotal = data?.total ?? this.quarantine.length;
                this.quarantineNext = offset + (data?.limit ?? this.reviewPageSize);
            } catch {
                if (!more) {
                    this.quarantine = [];
                    this.quarantineTotal = 0;
                    this.quarantineNext = 0;
                }
            }
            if (this.quarantineTotal === 0) this.selected = {};
        },

        get selectedIds() {
            return Object.keys(this.selected).filter((id) => this.selected[id]);
        },

        get allSelected() {
            return this.quarantine.length > 0 && this.quarantine.every((q) => this.selected[q.memory.memoryId]);
        },

        get hasMoreQuarantine() {
            return this.quarantine.length < this.quarantineTotal;
        },

        toggleAll(checked) {
            this.selected = {};
            if (checked) {
                for (const q of this.quarantine) this.selected[q.memory.memoryId] = true;
            }
        },

        /** Selects every quarantined memory, not just the loaded page. */
        async selectEverything() {
            this.reviewBusy = true;
            try {
                const data = await api.get(`${this.base}/quarantine/ids`);
                this.selected = {};
                for (const id of data?.ids || []) this.selected[id] = true;
            } catch (e) {
                Alpine.store("toast").error("Could not select all: " + e.message);
            }
            this.reviewBusy = false;
        },

        preview300(text) {
            return text && text.length > 300 ? text.slice(0, 300) + "…" : text;
        },

        purgeSource(q) {
            const where = q.purgeChannelId ? this.prettyName(q.purgeChannelId) : "all channels";
            return `From a deletion of ${where} on ${this.formatDateTime(q.purgedAt)}`;
        },

        askDelete(memoryId) {
            this.selected = { [memoryId]: true };
            this.showBulkDeleteModal = true;
        },

        /** Keeps or deletes ids in sequential batches of at most 1000 (the server limit); stops at the first error. */
        async decide(ids, keep) {
            if (ids.length === 0) return;
            const batchSize = 1000;
            this.reviewBusy = true;
            let done = 0;
            let affected = 0;
            let skipped = 0;
            try {
                for (let i = 0; i < ids.length; i += batchSize) {
                    const batch = ids.slice(i, i + batchSize);
                    this.reviewProgress = ids.length > batchSize ? `${done} of ${ids.length}…` : "";
                    const r = await api.post(`${this.base}/quarantine/${keep ? "keep" : "delete"}`, { memoryIds: batch });
                    done += batch.length;
                    affected += r.affected;
                    skipped += r.skipped?.length || 0;
                    for (const id of batch) delete this.selected[id];
                }
                const note = skipped ? ` (${skipped} no longer in review)` : "";
                Alpine.store("toast").success(`${keep ? "Kept" : "Deleted"} ${affected} memories${note}`);
            } catch (e) {
                const progress = ids.length > batchSize ? ` after ${done} of ${ids.length}` : "";
                Alpine.store("toast").error(`${keep ? "Keep" : "Delete"} stopped${progress}: ${e.message}`);
            }
            this.reviewProgress = "";
            this.showBulkDeleteModal = false;
            await Promise.all([this.loadQuarantine(), this.loadStatus()]);
            this.reviewBusy = false;
        },
    };
}
