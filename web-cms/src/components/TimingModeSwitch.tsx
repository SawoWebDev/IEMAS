import { useEffect, useState } from "react";
import { apiClient } from "../api/client";
import type { SystemSettingDto } from "../api/types";

const KEY = {
  test: "inquiry.test_clock_minutes",
  firstReply: "inquiry.first_response_business_hours",
  interval: "inquiry.reminder_interval_business_hours",
  reminders: "inquiry.reminders_before_escalation",
};

/** Other parts of the CMS (the header banner) listen for this to update without a reload. */
export const TIMING_MODE_EVENT = "iemas:timing-mode";

const num = (v: string | undefined, fallback: number) => {
  const n = Number(v);
  return Number.isFinite(n) && n > 0 ? n : fallback;
};

/**
 * One switch between the two ways the reminder and escalation clocks run:
 *  - Normal: real working hours (the setting every real customer inquiry should use).
 *  - Test: every hour counts as one minute, around the clock, so a person can watch a reminder and an escalation
 *    in about 15 minutes instead of two working days.
 * It only flips the existing "TEST MODE: run the clock 180 times faster" system setting.
 */
export default function TimingModeSwitch() {
  const [settings, setSettings] = useState<Map<string, SystemSettingDto> | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  function apply(list: SystemSettingDto[]) {
    setSettings(new Map(list.map((s) => [s.key, s])));
    window.dispatchEvent(new CustomEvent(TIMING_MODE_EVENT, { detail: list.find((s) => s.key === KEY.test)?.value === "true" }));
  }

  useEffect(() => {
    apiClient.get<SystemSettingDto[]>("/system-settings")
      .then((r) => apply(r.data))
      .catch(() => setError("Could not load the timing mode."));
  }, []);

  if (!settings) return error ? <div className="form-error">{error}</div> : null;

  const testMode = settings.get(KEY.test)?.value === "true";
  const first = num(settings.get(KEY.firstReply)?.value, 8);
  const interval = num(settings.get(KEY.interval)?.value, 3);
  const reminders = Math.round(num(settings.get(KEY.reminders)?.value, 2));
  // Deadline, then a reminder every interval, then the escalation one interval after the last reminder.
  const escalationAfter = first + interval * (reminders + 1);

  async function choose(test: boolean) {
    if (test === testMode || busy) return;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const res = await apiClient.put<SystemSettingDto[]>("/system-settings", { values: { [KEY.test]: test ? "true" : "false" } });
      apply(res.data);
      setNotice(test
        ? "Test timing is ON. Inquiries already open speed up too; the next one-minute check picks it up."
        : "Back to normal timing. Reminders and escalations follow real working hours again.");
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Could not change the timing mode.");
    } finally {
      setBusy(false);
    }
  }

  const option = (active: boolean, test: boolean, title: string, subtitle: string) => (
    <button type="button" onClick={() => choose(test)} disabled={busy} aria-pressed={active}
      style={{
        flex: "1 1 260px", textAlign: "left", padding: "10px 14px", borderRadius: 8, cursor: busy ? "wait" : "pointer",
        border: `2px solid ${active ? (test ? "#d97706" : "var(--color-accent, #2563eb)") : "var(--color-border)"}`,
        background: active ? (test ? "rgba(217,119,6,0.12)" : "var(--color-accent-soft)") : "var(--color-surface)",
        color: "inherit", fontWeight: active ? 600 : 400,
      }}>
      <div style={{ fontSize: 14 }}>{active ? "● " : "○ "}{title}</div>
      <div style={{ fontSize: 12, color: "var(--color-text-muted)", fontWeight: 400, marginTop: 2 }}>{subtitle}</div>
    </button>
  );

  return (
    <section style={{ border: "1px solid var(--color-border)", borderRadius: 8, padding: "12px 16px", margin: "8px 0 16px", background: "var(--color-surface)" }}>
      <h2 style={{ fontSize: 16, margin: 0 }}>Timing mode: reminders and escalation</h2>
      <p style={{ color: "var(--color-text-muted)", fontSize: 13, margin: "4px 0 10px", maxWidth: 820 }}>
        Choose how fast the agent is reminded and management is told. Use <b>Normal</b> for real customers. Use <b>Test</b> only to try the
        system out: it runs 180 times faster (1 hour = 20 seconds) so you can watch the whole thing, ending in the escalation email, in about 6 minutes.
      </p>
      <div style={{ display: "flex", gap: 12, flexWrap: "wrap" }}>
        {option(!testMode, false, "Normal", `Real working hours. Escalation after about ${escalationAfter} working hours (${reminders} reminder${reminders === 1 ? "" : "s"} first). Weekends and holidays do not count.`)}
        {option(testMode, true, "Test (fast)", `Every hour counts as 20 seconds, any time of day. Escalation after about ${Math.max(1, Math.round(escalationAfter / 3))} minutes (${reminders} reminder${reminders === 1 ? "" : "s"} first).`)}
      </div>
      {testMode && (
        <p style={{ margin: "10px 0 0", fontSize: 13, color: "#b45309" }}>
          <b>Test timing is on.</b> Real customers would be reminded and escalated within minutes. Switch back to Normal when you are done testing.
        </p>
      )}
      {error && <div className="form-error" style={{ marginTop: 8 }}>{error}</div>}
      {notice && <p style={{ margin: "10px 0 0", fontSize: 13 }}>{notice}</p>}
    </section>
  );
}
