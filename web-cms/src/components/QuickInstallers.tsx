import { useEffect, useState } from "react";
import { apiClient } from "../api/client";
import type { EmployeeDto } from "../api/types";

// Same terms as the full installer page: no expiry and no PC limit; an administrator can withdraw it later.
const NO_EXPIRY_DAYS = 36500;
const NO_LIMIT_PCS = 100000;

/**
 * Builds the one-file installer on the server and saves it in the browser. `email` is the Supervisor's address for
 * a Supervisor installer (no typing on the PC), or null for the employee installer (they type email and password).
 */
export async function downloadInstaller(email: string | null): Promise<void> {
  const serverUrl = window.location.origin;
  // Two steps: the server builds the installer and answers with a short-lived link, then the browser downloads that link
  // itself. Pulling the ~75 MB file through a script (XHR blob) was cut off partway in Chrome; a normal download works everywhere.
  const res = await apiClient.post("/agent-installers/package-exe/prepare", {
    emailAddress: email,
    selfEnrollment: !email,
    serverUrl,
    allowSelfSignedCertificate: serverUrl.toLowerCase().startsWith("https:"),
    validDays: NO_EXPIRY_DAYS,
    maxUses: NO_LIMIT_PCS,
  });
  const a = document.createElement("a");
  a.href = (res.data as { url: string }).url;
  a.download = (res.data as { fileName?: string }).fileName ?? "IEMAS-Agent-Setup.exe";
  document.body.appendChild(a);
  a.click();
  a.remove();
}

/** The server's error text from a failed installer request (a JSON body, or a Blob from the older download calls). */
export async function installerErrorText(err: any): Promise<string> {
  let text = "The installer could not be created.";
  const data = err?.response?.data;
  if (data instanceof Blob) {
    try { text = JSON.parse(await data.text()).message ?? text; } catch { /* keep the default text */ }
  } else if (typeof data?.message === "string") {
    text = data.message;
  }
  return text;
}

/**
 * Dashboard shortcut for setting up a PC quickly: open the CMS in the browser on the employee's or the supervisor's
 * PC, click one button, run the downloaded file. Builds the same one-file installer as Windows Agents > Download installer.
 */
export default function QuickInstallers() {
  const [supervisors, setSupervisors] = useState<EmployeeDto[]>([]);
  const [available, setAvailable] = useState(true);
  const [busyKey, setBusyKey] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);


  const [release, setRelease] = useState<{ version: string | null; autoUpdate: boolean; pcsOnOlderVersion: number; problem: string | null } | null>(null);
  const [updating, setUpdating] = useState(false);

  const loadRelease = () =>
    apiClient.get("/agent-installers/release").then((r) => setRelease(r.data)).catch(() => undefined);

  async function updateNow() {
    setUpdating(true);
    setError(null);
    setMessage(null);
    try {
      const res = await apiClient.post<{ sent: number }>("/agent-installers/update-now");
      setMessage(res.data.sent > 0
        ? `Asked ${res.data.sent} connected PC${res.data.sent === 1 ? "" : "s"} to update now. Each downloads the new Agent and restarts by itself within a minute or so. PCs on Agent 1.6.0 or older (and PCs that are off) update on their normal 30-minute check or when they next connect.`
        : "No PC is connected right now. PCs update on their own within 30 minutes of connecting.");
      setTimeout(loadRelease, 60000);
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Could not ask the PCs to update.");
    } finally {
      setUpdating(false);
    }
  }

  useEffect(() => {
    loadRelease();
    apiClient.get<EmployeeDto[]>("/employees")
      .then((r) => setSupervisors(r.data.filter((e) => e.isManagement && e.isActive).sort((a, b) => a.fullName.localeCompare(b.fullName))))
      .catch(() => undefined);
    apiClient.get<{ available: boolean }>("/agent-installers/availability")
      .then((r) => setAvailable(r.data.available))
      .catch(() => undefined);
  }, []);

  async function download(key: string, email: string | null, label: string) {
    setBusyKey(key);
    setError(null);
    setMessage(null);
    try {
      await downloadInstaller(email);
      setMessage(email
        ? `${label} installer downloaded. Run it on ${label}'s PC: it installs and connects by itself, with nothing to type.`
        : "Employee installer downloaded. Run it on the employee's PC, then they type their work email and password once.");
    } catch (err: any) {
      setError(await installerErrorText(err));
    } finally {
      setBusyKey(null);
    }
  }

  const disabled = busyKey !== null || !available;
  // Shown first in the button tooltips, so you can see which Agent version the download will carry.
  const agentVersionTip = release?.version ? `Installs IEMAS Agent v${release.version}. ` : "";

  return (
    <section style={{ border: "1px solid var(--color-border)", borderRadius: 8, padding: "12px 16px", margin: "12px 0 18px", background: "var(--color-surface)" }}>
      <h2 style={{ fontSize: 16, margin: 0 }}>Set up a PC</h2>
      <p style={{ color: "var(--color-text-muted)", fontSize: 13, margin: "4px 0 10px", maxWidth: 820 }}>
        Sitting at the employee's or supervisor's PC? Open this page there, click the right button, then double-click the file that downloads.
        About 75 MB. It replaces any older IEMAS Agent on that PC.
      </p>

      <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "center" }}>
        <button className="btn-primary" disabled={disabled} onClick={() => download("employee", null, "Employee")}
                data-tip={`${agentVersionTip}For an employee PC. The employee types their work email and password once; IEMAS sets up everything else.`}>
          {busyKey === "employee" ? "Preparing..." : "Employee PC installer"}
        </button>
        {supervisors.map((s) => (
          <button key={s.id} disabled={disabled} onClick={() => download(s.id, s.email, s.fullName)}
                  data-tip={`${agentVersionTip}For ${s.fullName}'s PC. No typing: it connects by itself and shows escalation pop-ups for ${s.fullName}.`}>
            {busyKey === s.id ? "Preparing..." : `Supervisor: ${s.fullName}`}
          </button>
        ))}
      </div>

      {release && !release.problem && (
        <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "center", marginTop: 12, paddingTop: 10, borderTop: "1px solid var(--color-border)" }}>
          <span style={{ fontSize: 13 }}>
            Agent on the server: <b>{release.version ?? "unknown"}</b>.{" "}
            {release.pcsOnOlderVersion > 0
              ? <><b>{release.pcsOnOlderVersion}</b> PC{release.pcsOnOlderVersion === 1 ? " is" : "s are"} on an older version.</>
              : "All PCs are up to date."}
          </span>
          {release.pcsOnOlderVersion > 0 && (
            <button disabled={updating || !release.autoUpdate} onClick={updateNow}
                    data-tip={release.autoUpdate
                      ? "Asks every connected PC to update right now instead of waiting for its 30-minute check. Works on PCs that already run Agent 1.7 or newer; older ones update on their normal check."
                      : "Automatic updates are off. Turn on \"Update the Agent on PCs automatically\" under System → Settings → PC setup."}>
              {updating ? "Asking..." : "Update PCs now"}
            </button>
          )}
        </div>
      )}

      {supervisors.length === 0 && (
        <p style={{ color: "var(--color-text-muted)", fontSize: 12, margin: "8px 0 0" }}>
          No Supervisors yet. A Supervisor installer button appears here for each user with the Supervisor role (Users page).
        </p>
      )}
      {!available && <div className="form-error" style={{ marginTop: 8 }}>The Agent files are not on the server, so installers cannot be built.</div>}
      {error && <div className="form-error" style={{ marginTop: 8 }}>{error}</div>}
      {message && <p style={{ margin: "8px 0 0", fontSize: 13 }}>{message}</p>}
    </section>
  );
}
