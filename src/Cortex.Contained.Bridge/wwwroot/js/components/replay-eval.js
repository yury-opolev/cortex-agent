"use strict";

/**
 * "Replay evaluation (ambient mode)" on the Recall page (docs/replay-eval.md): find past sessions, confirm them with
 * the cost estimate, start/resume/cancel the run, calibrate the judge on sampled pairs, open any judged pair and read
 * the report. The status (ids and numbers) is polled every 5 s only while the run is running: the first load resumes
 * polling of a running run, leaving the page stops it. Pair text is decrypted for one request at a time with the
 * grading grant, shown with x-text only and never cached or logged.
 */
const replayEvalTypes = [
    { id: "gym", label: "Gym" },
    { id: "ai-topics", label: "AI topics" },
    { id: "hardware", label: "Hardware" },
    { id: "other", label: "Other" },
];

const replayEvalCriteria = [
    { id: "thread", label: "Thread" },
    { id: "correct", label: "Correct" },
    { id: "action", label: "Action" },
    { id: "channel", label: "Channel" },
    { id: "useful", label: "Useful" },
];

function replayEvalPanel() {
    return {
        get tenantId() { return Alpine.store("router").tenantId; },
        get base() { return `/api/tenants/${encodeURIComponent(this.tenantId)}/eval/replay`; },

        types: replayEvalTypes,
        criteria: replayEvalCriteria,
        run: null,
        report: null,
        reportText: null,
        error: "",
        busy: false,
        timer: null,
        pollFailures: 0,
        nextUid: 1,
        queries: [],
        selected: [],
        confirmForm: { password: "", budget: null },
        startForm: { password: "", budget: null },
        calib: { password: "", grant: "", busy: false, error: "" },
        view: { kind: "", pair: null },
        openForm: { comparisonId: "", pointId: "" },
        sim: { password: "", budget: null, selected: [], transcript: null },

        async init() {
            this.addQuery();
            await this.load();
        },

        destroy() {
            this.stopPolling();
            this.forget();
        },

        // ── Status and polling ──────────────────────────────────
        async load() {
            try {
                this.apply(await api.get(this.base));
                this.error = "";
                this.pollFailures = 0;
            } catch (e) {
                this.error = e.body?.error || e.message;
                // A gone agent or tenant must not keep a 5 s loop alive.
                if (++this.pollFailures >= 6) this.stopPolling();
            }
        },

        apply(run) {
            if (!run) return;
            const previous = this.run?.status;
            this.run = run;
            if (run.reportJson !== this.reportText) {
                this.reportText = run.reportJson;
                try {
                    this.report = run.reportJson ? JSON.parse(run.reportJson) : null;
                } catch {
                    this.report = null;
                }
            }
            if (this.selected.length === 0 && run.selected.length > 0) this.selected = [...run.selected];
            if (this.confirmForm.budget === null) this.confirmForm.budget = run.budgetUsd;
            if (run.status === "running") this.startPolling();
            else this.stopPolling();
            if (previous === "running" && run.status !== "running") {
                if (run.status === "completed") Alpine.store("toast").success("Replay evaluation finished");
                else Alpine.store("toast").error(run.message || `Replay evaluation ${run.status}`);
            }
        },

        startPolling() {
            if (!this.timer) this.timer = setInterval(() => this.load(), 5000);
        },

        stopPolling() {
            if (this.timer) clearInterval(this.timer);
            this.timer = null;
        },

        get running() { return this.run?.status === "running"; },

        get canStart() { return ["confirmed", "stopped", "cancelled"].includes(this.run?.status); },

        get expectedGenerations() { return (this.run?.points ?? 0) * (this.run?.configurations?.length ?? 0); },

        get expectedJudgements() { return (this.run?.points ?? 0) * (this.run?.comparisons?.length ?? 0); },

        get statusBadge() {
            const status = this.run?.status;
            return status === "running" ? "bg-primary"
                : status === "stopped" ? "bg-danger"
                : status === "completed" ? "bg-success"
                : status === "confirmed" ? "bg-info text-dark"
                : "bg-secondary";
        },

        // ── 1. Find sessions ────────────────────────────────────
        addQuery() {
            if (this.queries.length >= 12) return;
            this.queries.push({ uid: this.nextUid++, type: "gym", conversationId: "", from: "", to: "", topic: "" });
        },

        removeQuery(uid) {
            this.queries = this.queries.filter((q) => q.uid !== uid);
        },

        queryBody(q) {
            const iso = (value, label) => {
                const date = value ? new Date(value) : new Date(NaN);
                if (Number.isNaN(date.getTime())) throw new Error(`Choose a valid ${label} time.`);
                return date.toISOString();
            };
            return {
                type: q.type,
                conversationId: q.conversationId.trim() || null,
                from: iso(q.from, "start"),
                to: iso(q.to, "end"),
                topic: q.topic.trim() || null,
            };
        },

        async find() {
            let body;
            try {
                body = { queries: this.queries.map((q) => this.queryBody(q)) };
            } catch (e) {
                Alpine.store("toast").error(e.message);
                return;
            }
            this.busy = true;
            try {
                this.apply(await api.post(`${this.base}/find`, body));
                this.selected = this.run.candidates.map((s) => s.id);
                if (this.run.candidates.length === 0) Alpine.store("toast").error("No sessions found for these queries");
            } catch (e) {
                Alpine.store("toast").error(e.body?.error || e.message);
            } finally {
                this.busy = false;
            }
        },

        // ── 2. Choose and confirm ───────────────────────────────
        toggle(id) {
            this.selected = this.selected.includes(id) ? this.selected.filter((x) => x !== id) : [...this.selected, id];
        },

        get selectedOwnerMessages() {
            return (this.run?.candidates ?? []).filter((s) => this.selected.includes(s.id)).reduce((n, s) => n + s.ownerMessages, 0);
        },

        async confirmSessions() {
            const ok = await this.control("confirm", { password: this.confirmForm.password, sessionIds: this.selected, budgetUsd: Number(this.confirmForm.budget) || null }, null);
            this.confirmForm.password = "";
            if (ok && this.run?.estimate) Alpine.store("toast").success(`Confirmed ${this.run.points} decision points; estimate up to $${this.money(this.run.estimate.usd)}`);
        },

        // ── 3. Run ──────────────────────────────────────────────
        async control(action, body, done) {
            this.busy = true;
            try {
                const result = await api.post(`${this.base}/${action}`, body);
                this.apply(result.run);
                if (done) Alpine.store("toast").success(done);
                return true;
            } catch (e) {
                if (e.body?.run) this.apply(e.body.run);
                Alpine.store("toast").error(e.body?.error || e.message);
                return false;
            } finally {
                this.busy = false;
            }
        },

        async startRun(action) {
            const newBudget = Number(this.startForm.budget) > 0 ? Number(this.startForm.budget) : null;
            const budget = newBudget ?? this.run?.budgetUsd;
            const message = action === "start"
                ? `Replay ${this.run.points} decision points × ${this.run.configurations.length} configurations? Estimated up to $${this.money(this.run.estimate?.usd)} (no cache discounts). The run stops at the budget of $${this.money(budget)}; it runs for hours and you can close this page.`
                : `Continue the run where it stopped? Finished replies and judgements are kept. It stops at the budget of $${this.money(budget)} ($${this.money(this.run.spentUsd)} spent so far).`;
            if (!(await Alpine.store("confirm").ask({ title: action === "start" ? "Start replay evaluation" : "Resume replay evaluation", message, confirmText: action === "start" ? "Start" : "Resume" }))) return;
            const body = { password: this.startForm.password };
            if (newBudget) body.budgetUsd = newBudget;
            await this.control(action, body, action === "start" ? "Replay evaluation started" : "Replay evaluation resumed");
            this.startForm.password = "";
        },

        async cancelRun() {
            if (!(await Alpine.store("confirm").ask({ title: "Cancel replay evaluation", message: "Cancel the run? Its progress is kept; Resume continues it.", confirmText: "Cancel run", cancelText: "Keep running", danger: true }))) return;
            await this.control("cancel", {}, "Replay evaluation cancelled");
        },

        // ── 4. Pairs: calibration and any judged pair ───────────
        get calibrationLocked() { return !!this.run?.calibration?.submitted; },

        get calibrationComplete() {
            const c = this.run?.calibration;
            return !!c && c.total > 0 && c.chosen === c.total;
        },

        async ensureGrant() {
            if (this.calib.grant) return true;
            try {
                const session = await api.post(`/api/tenants/${encodeURIComponent(this.tenantId)}/eval/grading/session`, { password: this.calib.password });
                this.calib.grant = session.grant;
                this.calib.password = "";
                return true;
            } catch (e) {
                this.calib.error = e.body?.error || e.message;
                return false;
            }
        },

        async grantCall(path, body) {
            const resp = await fetch(`${this.base}/${path}`, {
                method: "POST",
                headers: { "Content-Type": "application/json", "X-Grading-Grant": this.calib.grant },
                body: JSON.stringify(body ?? {}),
                cache: "no-store",
            });
            const data = await resp.json().catch(() => ({}));
            if (!resp.ok) {
                if (data.grantExpired) this.calib.grant = "";
                const error = new Error(data.error || `HTTP ${resp.status}`);
                error.body = data;
                throw error;
            }
            return data;
        },

        async openCalibration() {
            this.calib.busy = true;
            this.calib.error = "";
            if (await this.ensureGrant()) {
                const c = this.run?.calibration;
                await this.showPair(c && !c.submitted ? Math.min(c.chosen, Math.max(0, c.total - 1)) : 0);
            }
            this.calib.busy = false;
        },

        async showPair(index) {
            if (index < 0) return;
            this.calib.busy = true;
            try {
                const pair = await this.grantCall(`pairs/${index}`);
                this.view = pair.exists ? { kind: "calibration", pair } : { kind: "", pair: null };
                this.calib.error = pair.exists ? "" : (pair.message || "No such pair.");
            } catch (e) {
                this.view = { kind: "", pair: null };
                this.calib.error = e.message;
            }
            this.calib.busy = false;
        },

        async choose(choice) {
            const pair = this.view.pair;
            if (!pair || this.view.kind !== "calibration" || this.calib.busy || this.calibrationLocked) return;
            this.calib.busy = true;
            try {
                this.apply(await this.grantCall(`pairs/${pair.index}/choice`, { choice }));
                this.calib.busy = false;
                await this.showPair(pair.index + 1 < pair.total ? pair.index + 1 : 0);
            } catch (e) {
                this.calib.error = e.message;
                this.calib.busy = false;
            }
        },

        // "Submit": the judge's choices are revealed and the agreement goes into the report; the choices are locked.
        async submitCalibration() {
            if (this.calib.busy || !this.calibrationComplete || this.calibrationLocked) return;
            if (!(await Alpine.store("confirm").ask({ title: "Submit calibration", message: "Submit your choices? The judge's choices are revealed, the agreement is added to the report and your choices are locked.", confirmText: "Submit and lock" }))) return;
            this.calib.busy = true;
            try {
                const result = await this.grantCall("calibration/submit");
                this.apply(result.run);
                Alpine.store("toast").success("Calibration submitted: the agreement is in the report");
                this.calib.busy = false;
                await this.showPair(this.view.pair?.index ?? 0);
            } catch (e) {
                if (e.body?.run) this.apply(e.body.run);
                this.calib.error = e.message;
                this.calib.busy = false;
            }
        },

        async openPair() {
            if (!this.openForm.comparisonId || !this.openForm.pointId) return;
            this.calib.busy = true;
            this.calib.error = "";
            if (await this.ensureGrant()) {
                try {
                    const pair = await this.grantCall("pairs/open", { comparisonId: this.openForm.comparisonId, pointId: this.openForm.pointId });
                    this.view = pair.exists ? { kind: "open", pair } : { kind: "", pair: null };
                    this.calib.error = pair.exists ? "" : (pair.message || "No such pair.");
                } catch (e) {
                    this.view = { kind: "", pair: null };
                    this.calib.error = e.message;
                }
            }
            this.calib.busy = false;
        },

        closePair() {
            this.view = { kind: "", pair: null };
        },

        get pairTitle() {
            const p = this.view.pair;
            if (!p) return "";
            return this.view.kind === "calibration"
                ? `Calibration pair ${p.index + 1} of ${p.total} · ${p.channel}`
                : `${p.comparisonId} · ${p.pointId} · ${p.channel} (A = challenger, B = baseline)`;
        },

        get judgeText() {
            const p = this.view.pair;
            if (!p?.judgeChoice) return "";
            if (this.view.kind === "calibration") return `Judge: ${p.judgeChoice} · You: ${p.ownerChoice ?? "–"}`;
            const winner = p.judgeChoice === "challenger" ? "A (challenger)" : p.judgeChoice === "baseline" ? "B (baseline)" : "tie";
            return `Judge: ${winner}${p.judgeReason ? " — " + p.judgeReason : ""}`;
        },

        // ── Closed-loop simulations (illustrations, not evidence) ─
        get simulationCandidates() {
            return (this.run?.candidates ?? []).filter((s) => this.run.selected.includes(s.id));
        },

        toggleSim(id) {
            const picked = this.sim.selected;
            this.sim.selected = picked.includes(id) ? picked.filter((x) => x !== id) : picked.length < 3 ? [...picked, id] : picked;
        },

        async simulate() {
            const message = `Simulate ${this.sim.selected.length} session(s) with every configuration? An LLM plays you for up to 10 turns from each session's first message; tool calls get stub answers and nothing runs or is sent. It adds to the spend ($${this.money(this.run.spentUsd)} so far) and stops at the budget.`;
            if (!(await Alpine.store("confirm").ask({ title: "Closed-loop simulation", message, confirmText: "Simulate" }))) return;
            const body = { password: this.sim.password, sessionIds: this.sim.selected };
            if (Number(this.sim.budget) > 0) body.budgetUsd = Number(this.sim.budget);
            await this.control("simulate", body, "Simulation started");
            this.sim.password = "";
        },

        async openSimulation(s) {
            this.calib.busy = true;
            this.calib.error = "";
            if (await this.ensureGrant()) {
                try {
                    const transcript = await this.grantCall("simulations/open", { sessionId: s.sessionId, configurationId: s.configurationId });
                    this.sim.transcript = transcript.exists ? transcript : null;
                    this.calib.error = transcript.exists ? "" : (transcript.message || "No such simulation.");
                } catch (e) {
                    this.sim.transcript = null;
                    this.calib.error = e.message;
                }
            }
            this.calib.busy = false;
        },

        // ── Formatting ──────────────────────────────────────────
        typeLabel(id) { return replayEvalTypes.find((t) => t.id === id)?.label || id; },

        when(value) { return value ? new Date(value).toLocaleString() : "—"; },

        money(x) { return x === null || x === undefined ? "—" : Number(x).toFixed(2); },

        number(x, digits = 2) { return x === null || x === undefined ? "—" : Number(x).toFixed(digits); },

        pct(rate) {
            if (!rate || rate.total === 0) return "—";
            const p = (x) => (x * 100).toFixed(0);
            return `${p(rate.rate)}% [${p(rate.low)}–${p(rate.high)}] of ${rate.total}`;
        },

        ms(x) { return x ? `${Math.round(x)} ms` : "—"; },

        wtl(v) { return v ? `${v.wins} / ${v.ties} / ${v.losses}` : "—"; },

        percent(done, total) { return total > 0 ? Math.min(100, Math.round((done / total) * 100)) : 0; },

        forget() {
            this.confirmForm.password = "";
            this.startForm.password = "";
            this.calib = { password: "", grant: "", busy: false, error: "" };
            this.view = { kind: "", pair: null };
            this.sim = { password: "", budget: null, selected: [], transcript: null };
        },
    };
}
