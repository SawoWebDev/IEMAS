import { useEffect, useMemo, useState } from "react";
import { apiClient } from "../api/client";

interface AbsenceDto {
  id: string;
  employeeId: string;
  employeeName: string;
  startDate: string; // yyyy-mm-dd
  endDate: string;
  reason: string;
  coverEmployeeId: string | null;
  coverName: string | null;
  createdByEmail: string | null;
  createdAt: string;
  state: "Now" | "Upcoming" | "Ended" | "Cancelled";
}

interface PersonToday {
  employeeId: string;
  fullName: string;
  status: "Away" | "Online" | "OnLate" | "NotOnYet" | "NotExpectedYet" | "Offline" | "NoAgent" | "DayOff";
  detail: string;
  firstSeenToday: string | null;
  openInquiries: number;
  absenceId: string | null;
  supervisorTold: boolean;
}

interface Overview {
  today: string;
  workingDay: boolean;
  expectedBy: string;
  checkEnabled: boolean;
  people: PersonToday[];
  absences: AbsenceDto[];
}

const REASONS = ["Leave", "Sick leave", "Training", "Out of office / field work", "Other"];

const STATUS: Record<PersonToday["status"], { label: string; color: string }> = {
  Online: { label: "In", color: "#16a34a" },
  Offline: { label: "Was in", color: "#64748b" },
  OnLate: { label: "Late", color: "#d97706" },
  NotExpectedYet: { label: "Not on yet", color: "#64748b" },
  NotOnYet: { label: "PC not on", color: "#dc2626" },
  Away: { label: "Away", color: "#7c3aed" },
  NoAgent: { label: "No Agent", color: "#94a3b8" },
  DayOff: { label: "Day off", color: "#94a3b8" },
};

/** yyyy-mm-dd -> "Wed 3 Dec". Built from the parts so the browser's time zone cannot shift the day. */
function day(iso: string) {
  const [y, m, d] = iso.split("-").map(Number);
  return new Date(Date.UTC(y, m - 1, d)).toLocaleDateString(undefined, { weekday: "short", day: "numeric", month: "short", timeZone: "UTC" });
}
const range = (a: AbsenceDto) => (a.startDate === a.endDate ? day(a.startDate) : `${day(a.startDate)} – ${day(a.endDate)}`);

/**
 * Dashboard "Attendance": who is in, late, not at the PC or away today, and the absences logged by administrators.
 * An absence can be logged for today or in advance; while it lasts the person is not flagged, and their inquiries
 * go to the person covering (or their supervisor is told about new ones).
 */
export default function AttendancePanel({ canEdit }: { canEdit: boolean }) {
  const [data, setData] = useState<Overview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [showForm, setShowForm] = useState(false);
  const [form, setForm] = useState({ employeeId: "", startDate: "", endDate: "", reason: REASONS[0], otherReason: "", coverEmployeeId: "" });

  async function load() {
    try {
      const res = await apiClient.get<Overview>("/attendance/today");
      setData(res.data);
      setForm((f) => (f.startDate ? f : { ...f, startDate: res.data.today, endDate: res.data.today }));
    } catch {
      setError("Could not load attendance.");
    }
  }

  useEffect(() => {
    load();
    const timer = window.setInterval(load, 60000);
    return () => window.clearInterval(timer);
  }, []);

  const upcoming = useMemo(() => (data?.absences ?? []).filter((a) => a.state === "Now" || a.state === "Upcoming"), [data]);

  async function create(body: { employeeId: string; startDate: string; endDate: string; reason: string; coverEmployeeId: string | null }, done: string) {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      await apiClient.post("/attendance/absences", body);
      setNotice(done);
      await load();
      return true;
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Could not save the absence.");
      return false;
    } finally {
      setBusy(false);
    }
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!data) return;
    const reason = form.reason === "Other" ? form.otherReason.trim() || "Other" : form.reason;
    const who = data.people.find((p) => p.employeeId === form.employeeId)?.fullName ?? "They";
    const cover = data.people.find((p) => p.employeeId === form.coverEmployeeId)?.fullName;
    const ok = await create(
      { employeeId: form.employeeId, startDate: form.startDate, endDate: form.endDate, reason, coverEmployeeId: form.coverEmployeeId || null },
      `${who} is logged as away (${reason}) ${form.startDate === form.endDate ? `on ${day(form.startDate)}` : `from ${day(form.startDate)} to ${day(form.endDate)}`}. `
        + (cover ? `${cover} gets their inquiries meanwhile.` : "Their supervisor is told about new inquiries."),
    );
    if (ok) {
      setShowForm(false);
      setForm({ employeeId: "", startDate: data.today, endDate: data.today, reason: REASONS[0], otherReason: "", coverEmployeeId: "" });
    }
  }

  async function markAwayToday(p: PersonToday) {
    if (!data || !window.confirm(`Mark ${p.fullName} as away today (${day(data.today)})?\n\nThey will not get reminder pop-ups today and their supervisor is told about new inquiries. Use "Log an absence" to choose someone to cover or more days.`)) return;
    await create({ employeeId: p.employeeId, startDate: data.today, endDate: data.today, reason: "Leave", coverEmployeeId: null },
      `${p.fullName} is marked away today.`);
  }

  async function cancel(a: AbsenceDto) {
    const what = a.state === "Now" ? `End ${a.employeeName}'s absence now (they are back)?` : `Cancel ${a.employeeName}'s absence (${range(a)})?`;
    if (!window.confirm(what)) return;
    setError(null);
    setNotice(null);
    try {
      await apiClient.post(`/attendance/absences/${a.id}/cancel`);
      setNotice(a.state === "Now" ? `${a.employeeName} is back. Inquiries moved to the cover stay with the cover.` : "Absence cancelled.");
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Could not cancel the absence.");
    }
  }

  if (!data) return error ? <div className="form-error">{error}</div> : null;

  const needsAttention = data.people.filter((p) => p.status === "NotOnYet").length;

  return (
    <section style={panel}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
        <div>
          <h2 style={{ fontSize: 16, margin: 0 }}>
            Attendance today · {day(data.today)}
            {needsAttention > 0 && <span style={{ ...chip, background: "#dc2626", marginLeft: 8 }}>{needsAttention} PC{needsAttention === 1 ? "" : "s"} not on</span>}
          </h2>
          <p style={muted}>
            {data.workingDay
              ? <>PCs are expected on by <b>{data.expectedBy}</b>. {data.checkEnabled ? "If a PC is not on by then, the person's supervisor gets one pop-up and email." : "The supervisor check is switched off (System Settings → Attendance)."}</>
              : "Not a working day: nobody is expected."}
            {" "}People logged as away are not flagged and get no reminders.
          </p>
        </div>
        {canEdit && <button className="btn-primary" onClick={() => setShowForm((s) => !s)}>{showForm ? "Close" : "Log an absence"}</button>}
      </div>

      {error && <div className="form-error" style={{ marginTop: 8 }}>{error}</div>}
      {notice && <div style={{ marginTop: 8, color: "var(--color-success)" }}>{notice}</div>}

      {showForm && canEdit && (
        <form onSubmit={submit} style={formRow}>
          <label style={label}>Who is away
            <select required value={form.employeeId} onChange={(e) => setForm({ ...form, employeeId: e.target.value, coverEmployeeId: form.coverEmployeeId === e.target.value ? "" : form.coverEmployeeId })}>
              <option value="">Choose…</option>
              {data.people.map((p) => <option key={p.employeeId} value={p.employeeId}>{p.fullName}</option>)}
            </select>
          </label>
          <label style={label}>From
            <input type="date" required value={form.startDate} min={data.today}
              onChange={(e) => setForm({ ...form, startDate: e.target.value, endDate: form.endDate < e.target.value ? e.target.value : form.endDate })} />
          </label>
          <label style={label}>Until (last day away)
            <input type="date" required value={form.endDate} min={form.startDate || data.today} onChange={(e) => setForm({ ...form, endDate: e.target.value })} />
          </label>
          <label style={label}>Reason
            <select value={form.reason} onChange={(e) => setForm({ ...form, reason: e.target.value })}>
              {REASONS.map((r) => <option key={r}>{r}</option>)}
            </select>
          </label>
          {form.reason === "Other" && (
            <label style={label}>Describe
              <input value={form.otherReason} maxLength={200} onChange={(e) => setForm({ ...form, otherReason: e.target.value })} placeholder="e.g. Trade fair" />
            </label>
          )}
          <label style={label}>Covered by (optional)
            <select value={form.coverEmployeeId} onChange={(e) => setForm({ ...form, coverEmployeeId: e.target.value })}>
              <option value="">Nobody – tell the supervisor</option>
              {data.people.filter((p) => p.employeeId !== form.employeeId).map((p) => <option key={p.employeeId} value={p.employeeId}>{p.fullName}</option>)}
            </select>
          </label>
          <button type="submit" className="btn-primary" disabled={busy}>{busy ? "Saving…" : "Save absence"}</button>
          <p style={{ ...muted, width: "100%", margin: 0 }}>
            Log it in advance or for today. With a cover, the person's open and new inquiries go to the cover, who should reply from the
            away person's mailbox if they can, or mark the inquiry done in the Agent. Without a cover, the supervisor gets a pop-up for each
            new inquiry, and unanswered ones still escalate to the supervisor on time.
          </p>
        </form>
      )}

      <table style={{ width: "100%", marginTop: 12, fontSize: 13, borderCollapse: "collapse" }}>
        <thead>
          <tr style={{ textAlign: "left", color: "var(--color-text-muted)" }}>
            <th style={th}>Agent</th><th style={th}>Today</th><th style={th}>Details</th><th style={th}>Open inquiries</th>{canEdit && <th style={th} />}
          </tr>
        </thead>
        <tbody>
          {data.people.map((p) => (
            <tr key={p.employeeId} style={{ borderTop: "1px solid var(--color-border)" }}>
              <td style={td}>{p.fullName}</td>
              <td style={td}><span style={{ ...chip, background: STATUS[p.status].color }}>{STATUS[p.status].label}</span></td>
              <td style={td}>{p.detail}{p.supervisorTold && p.status !== "Away" && <span style={{ color: "var(--color-text-muted)" }}> Supervisor told.</span>}</td>
              <td style={td}>{p.openInquiries}</td>
              {canEdit && (
                <td style={{ ...td, whiteSpace: "nowrap" }}>
                  {p.status === "Away"
                    ? (() => { const a = data.absences.find((x) => x.id === p.absenceId); return a ? <button onClick={() => cancel(a)}>Back today</button> : null; })()
                    : <button onClick={() => markAwayToday(p)} disabled={busy}>Mark away today</button>}
                </td>
              )}
            </tr>
          ))}
          {data.people.length === 0 && <tr><td style={td} colSpan={5}>No agents yet.</td></tr>}
        </tbody>
      </table>

      <div style={{ marginTop: 14 }}>
        <div style={{ fontWeight: 600, fontSize: 13 }}>Absences now and coming up</div>
        {upcoming.length === 0 ? (
          <p style={muted}>None logged.</p>
        ) : (
          <table style={{ width: "100%", marginTop: 6, fontSize: 13, borderCollapse: "collapse" }}>
            <tbody>
              {upcoming.map((a) => (
                <tr key={a.id} style={{ borderTop: "1px solid var(--color-border)" }}>
                  <td style={td}><b>{a.employeeName}</b></td>
                  <td style={td}>{range(a)}</td>
                  <td style={td}>{a.reason}</td>
                  <td style={td}>{a.coverName ? `Covered by ${a.coverName}` : "Supervisor is told"}</td>
                  <td style={td}><span style={{ ...chip, background: a.state === "Now" ? "#7c3aed" : "#64748b" }}>{a.state === "Now" ? "Away now" : "Upcoming"}</span></td>
                  <td style={{ ...td, color: "var(--color-text-muted)" }}>{a.createdByEmail ? `by ${a.createdByEmail}` : ""}</td>
                  {canEdit && <td style={td}><button onClick={() => cancel(a)}>{a.state === "Now" ? "End (back)" : "Cancel"}</button></td>}
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </section>
  );
}

const panel: React.CSSProperties = { border: "1px solid var(--color-border)", borderRadius: 8, padding: "12px 16px", margin: "12px 0 18px", background: "var(--color-surface)" };
const muted: React.CSSProperties = { color: "var(--color-text-muted)", fontSize: 13, margin: "4px 0 0", maxWidth: 900 };
const chip: React.CSSProperties = { display: "inline-block", padding: "2px 8px", borderRadius: 10, color: "#fff", fontSize: 11, fontWeight: 700 };
const formRow: React.CSSProperties = { display: "flex", gap: 10, flexWrap: "wrap", alignItems: "end", marginTop: 12, padding: 12, border: "1px dashed var(--color-border)", borderRadius: 8 };
const label: React.CSSProperties = { display: "flex", flexDirection: "column", gap: 4, fontSize: 12 };
const th: React.CSSProperties = { padding: "6px 8px", fontWeight: 600 };
const td: React.CSSProperties = { padding: "6px 8px", verticalAlign: "top" };
