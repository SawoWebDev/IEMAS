import { useEffect, useState } from "react";
import { apiClient } from "../../api/client";
import type { AgentDto, DepartmentDto, EmailAccountDto, EmployeeDto } from "../../api/types";
import { InfoTip, TipLabel } from "../../components/help/Tooltip";
import UserSetupWizard from "./UserSetupWizard";

export default function EmployeesPage() {
  const [employees, setEmployees] = useState<EmployeeDto[]>([]);
  const [departments, setDepartments] = useState<DepartmentDto[]>([]);
  const [mailboxes, setMailboxes] = useState<EmailAccountDto[]>([]);
  const [agents, setAgents] = useState<AgentDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const [fullName, setFullName] = useState("");
  const [email, setEmail] = useState("");
  const [wizardId, setWizardId] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [departmentId, setDepartmentId] = useState("");
  const [supervisorEmployeeId, setSupervisorEmployeeId] = useState("");
  const [isManagement, setIsManagement] = useState(false);

  const [editingId, setEditingId] = useState<string | null>(null);
  const [editForm, setEditForm] = useState<EditForm>(emptyEditForm);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);

  async function load() {
    setLoading(true);
    try {
      const [empRes, deptRes, mailRes, agentRes] = await Promise.all([
        apiClient.get<EmployeeDto[]>("/employees"),
        apiClient.get<DepartmentDto[]>("/departments"),
        apiClient.get<EmailAccountDto[]>("/email-accounts?purpose=0"),
        apiClient.get<AgentDto[]>("/agents"),
      ]);
      setEmployees(empRes.data);
      setDepartments(deptRes.data);
      setMailboxes(mailRes.data);
      setAgents(agentRes.data);
    } catch {
      setError("Failed to load employees or departments.");
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    load();
  }, []);

  async function handleCreate(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    setNotice(null);
    setAdding(true);
    try {
      const created = await apiClient.post<EmployeeDto>("/employees", {
        fullName,
        email,
        departmentId: departmentId || null,
        supervisorEmployeeId: supervisorEmployeeId || null,
        isManagement,
      });
      const result = `Added ${fullName}. Finish setting them up below.`;
      setWizardId(created.data.id);
      setNotice(result);
      setFullName("");
      setEmail("");
      setDepartmentId("");
      setSupervisorEmployeeId("");
      setIsManagement(false);
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to create employee.");
    } finally {
      setAdding(false);
    }
  }

  function startEdit(emp: EmployeeDto) {
    setError(null);
    setNotice(null);
    setEditingId(emp.id);
    setEditForm({
      fullName: emp.fullName,
      email: emp.email,
      isActive: emp.isActive,
      departmentId: emp.departmentId ?? "",
      supervisorEmployeeId: emp.supervisorEmployeeId ?? "",
      isManagement: emp.isManagement,
    });
  }

  async function saveEdit(emp: EmployeeDto) {
    setError(null);
    setNotice(null);
    setSaving(true);
    try {
      await apiClient.put(`/employees/${emp.id}`, {
        fullName: editForm.fullName,
        email: editForm.email,
        isActive: editForm.isActive,
        departmentId: editForm.departmentId || null,
        supervisorEmployeeId: editForm.supervisorEmployeeId || null,
        isManagement: editForm.isManagement,
      });
      setEditingId(null);
      setNotice(`Saved ${editForm.fullName}.`);
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to update employee.");
    } finally {
      setSaving(false);
    }
  }

  async function handleToggleActive(emp: EmployeeDto) {
    setError(null);
    try {
      await apiClient.post(`/employees/${emp.id}/${emp.isActive ? "deactivate" : "activate"}`);
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to update employee status.");
    }
  }

  async function handleDelete(emp: EmployeeDto) {
    if (!window.confirm(`Permanently delete ${emp.fullName} (${emp.email})? This cannot be undone.`)) return;
    setError(null);
    try {
      await apiClient.delete(`/employees/${emp.id}`);
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to delete employee.");
    }
  }

  async function handleTestEscalation(emp: EmployeeDto) {
    if (!window.confirm(`Send a sample escalation email, marked [TEST], to ${emp.supervisorEmployeeName} (${emp.fullName}'s supervisor)? No Case is changed.`)) return;
    setError(null);
    setNotice(null);
    try {
      const res = await apiClient.post<{ sent: boolean; recipientName: string; recipientEmail: string; error: string | null }>(
        "/escalations/test-email", { agentEmployeeId: emp.id });
      if (res.data.sent) {
        setNotice(`Test escalation email sent to ${res.data.recipientName} <${res.data.recipientEmail}>.`);
      } else {
        setError(`The test email could not be sent: ${res.data.error ?? "unknown error"}. Check Outbound Email.`);
      }
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to send the test escalation email.");
    }
  }

  async function handlePracticeInquiry(emp: EmployeeDto) {
    if (!window.confirm(
      `Send a PRACTICE inquiry to ${emp.fullName}'s mailbox?

` +
      "It is a sample customer email from the outbound account. On their PC they will see the new-email pop-up, then " +
      "(if they do not reply) the reminder, the escalation warning and the escalation, all within about 10 minutes. " +
      "The escalation email goes only to them, never to their supervisor.")) return;
    setError(null);
    setNotice(null);
    try {
      const res = await apiClient.post<{ sent: boolean; message: string; error: string | null }>(`/employees/${emp.id}/practice-inquiry`);
      if (res.data.sent) setNotice(res.data.message);
      else setError(res.data.message);
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to send the practice inquiry.");
    }
  }

  /** Everyone who can be chosen as a supervisor: active users with the Supervisor role. */
  const supervisorChoices = employees.filter((e) => e.isManagement && e.isActive);

  async function changeRole(emp: EmployeeDto, toSupervisor: boolean) {
    if (emp.isManagement === toSupervisor) return;
    const detail = toSupervisor
      ? `${emp.fullName} becomes a Supervisor: they only receive escalations, and can then be chosen as a supervisor for other users.`
      : `${emp.fullName} becomes an Agent: they handle customer email, so they need a mailbox and the Agent on their PC.`;
    if (!window.confirm(`${detail}\n\nContinue?`)) return;
    setError(null);
    setNotice(null);
    try {
      await apiClient.put(`/employees/${emp.id}`, {
        fullName: emp.fullName,
        email: emp.email,
        isActive: emp.isActive,
        departmentId: emp.departmentId,
        supervisorEmployeeId: emp.supervisorEmployeeId,
        isManagement: toSupervisor,
      });
      setNotice(`${emp.fullName} is now ${toSupervisor ? "a Supervisor. They can be chosen as a supervisor, and their installer is on the Dashboard." : "an Agent."}`);
      await load();
    } catch (err: any) {
      setError(err.response?.data?.message ?? "Failed to change the role.");
    }
  }

  function roleCell(emp: EmployeeDto) {
    const pill = (active: boolean, supervisor: boolean): React.CSSProperties => ({
      padding: "3px 10px",
      fontSize: 12,
      cursor: active ? "default" : "pointer",
      border: "1px solid var(--color-border)",
      background: active ? (supervisor ? "#7c3aed" : "var(--color-accent, #2563eb)") : "var(--color-surface)",
      color: active ? "#fff" : "inherit",
      fontWeight: active ? 700 : 400,
      borderRadius: supervisor ? "0 6px 6px 0" : "6px 0 0 6px",
    });
    return (
      <div style={{ display: "inline-flex", whiteSpace: "nowrap" }} role="group" aria-label={`Role of ${emp.fullName}`}>
        <button type="button" style={pill(!emp.isManagement, false)} aria-pressed={!emp.isManagement} onClick={() => changeRole(emp, false)}
                data-tip="Agent: handles customer email, mailbox read, PC gets pop-ups.">Agent</button>
        <button type="button" style={pill(emp.isManagement, true)} aria-pressed={emp.isManagement} onClick={() => changeRole(emp, true)}
                data-tip="Supervisor: only receives escalations (email, plus a pop-up if the Agent is installed on their PC).">Supervisor</button>
      </div>
    );
  }

  function mailboxCell(emp: EmployeeDto) {
    if (emp.isManagement) return <span style={{ color: "var(--color-text-muted)" }}>Not watched</span>;
    const own = mailboxes.filter((m) => m.ownerEmployeeId === emp.id);
    if (own.length === 0) return <span style={{ color: "var(--color-text-muted)" }}>None</span>;
    return own.map((m) => (
      <div key={m.id} title={m.lastTestError ?? undefined}>
        {m.emailAddress}{" "}
        <span style={{ color: !m.isActive || m.lastTestSucceeded === false ? "var(--color-danger)" : m.lastTestSucceeded ? "var(--color-success)" : "var(--color-text-muted)", fontSize: 12 }}>
          {!m.isActive ? "off" : m.lastTestSucceeded === false ? "login failed" : m.lastTestSucceeded ? "ok" : "not tested"}
        </span>
      </div>
    ));
  }

  function pcCell(emp: EmployeeDto) {
    if (emp.isManagement) return <span style={{ color: "var(--color-text-muted)" }}>—</span>;
    const own = agents.filter((a) => a.employeeId === emp.id && a.registrationStatus === 1);
    if (own.length === 0) return <span style={{ color: "var(--color-text-muted)" }}>Not installed</span>;
    const online = own.filter((a) => a.connectionStatus === 1).length;
    return <span style={{ color: online > 0 ? "var(--color-success)" : "var(--color-text-muted)" }}>{online > 0 ? `${online} online` : "Offline"}{own.length > 1 ? ` (of ${own.length})` : ""}</span>;
  }

  if (loading) return <p>Loading...</p>;

  return (
    <div>
      <h1>Users</h1>
      <p style={{ color: "var(--color-text-muted)", fontSize: 13 }}>
        The people IEMAS looks after, with their mailbox and PC at a glance. An Agent handles customer email (their mailbox is read and their PC gets pop-ups); a Supervisor only receives escalations. After you add someone, a short guided setup checks everything works. Agents can also add themselves: when they run the company installer and type their email and password, they appear here automatically. A Super
        Administrator sign-in such as admin@sawo.com is for access only and can't be used as an employee's email.
      </p>

      {wizardId && employees.find((e) => e.id === wizardId) && (
        <UserSetupWizard employee={employees.find((e) => e.id === wizardId)!} employees={employees} onClose={() => setWizardId(null)} onChanged={load} />
      )}

      {error && <div className="form-error">{error}</div>}
      {notice && <div style={{ color: "var(--color-success)", marginBottom: 12 }}>{notice}</div>}

      <form onSubmit={handleCreate} style={{ marginBottom: 24, display: "flex", gap: 8, flexWrap: "wrap", alignItems: "end" }}>
        <div>
          <label><TipLabel tip="The person's name as it should appear in pop-ups and reports.">Full name</TipLabel></label><br />
          <input value={fullName} onChange={(e) => setFullName(e.target.value)} required />
        </div>
        <div>
          <label><TipLabel tip="Their work email address.">Email</TipLabel></label><br />
          <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required />
        </div>
        <div>
          <label><TipLabel tip="Agent: handles customer email, so their mailbox is read and their PC gets pop-ups. Supervisor: only receives escalations and notifications; their mailbox is not read.">Role</TipLabel></label><br />
          <select value={isManagement ? "supervisor" : "agent"} onChange={(e) => setIsManagement(e.target.value === "supervisor")}>
            <option value="agent">Agent (handles customer email)</option>
            <option value="supervisor">Supervisor (receives escalations only)</option>
          </select>
        </div>
        <div>
          <label><TipLabel tip="Their department. The department's manager can be an escalation recipient.">Department</TipLabel></label><br />
          <select value={departmentId} onChange={(e) => setDepartmentId(e.target.value)}>
            <option value="">—</option>
            {departments.map((d) => (
              <option key={d.id} value={d.id}>{d.name}</option>
            ))}
          </select>
        </div>
        <div>
          <label><TipLabel tip="Their direct supervisor. Usually the first person told when one of their Cases is escalated. Only users with the Supervisor role are listed: to use someone else, switch their Role to Supervisor in the table below first.">Supervisor</TipLabel></label><br />
          <select value={supervisorEmployeeId} onChange={(e) => setSupervisorEmployeeId(e.target.value)}>
            <option value="">{supervisorChoices.length === 0 ? "— no Supervisors yet —" : "—"}</option>
            {supervisorChoices.map((e) => (
              <option key={e.id} value={e.id}>{e.fullName}</option>
            ))}
          </select>
        </div>
        <button type="submit" disabled={adding} data-tip="Add this person, then a guided setup opens: mailbox, PC and a practice run for an agent, or a test escalation email for a supervisor.">{adding ? "Adding..." : "Add User"}</button>
      </form>

      <table style={{ width: "100%", borderCollapse: "separate", borderSpacing: 0 }}>
        <thead>
          <tr>
            <th style={thStyle}>Name</th>
            <th style={thStyle}>Email</th>
            <th style={thStyle}>Department</th>
            <th style={thStyle}>Supervisor<InfoTip text="Their direct supervisor, with the department manager IEMAS uses for escalations below it. Inactive employees get no new Cases or pop-ups, but their history is kept." /></th>
            <th style={thStyle}>Role<InfoTip text="Agent: handles customer email, mailbox read, PC gets pop-ups. Supervisor: only receives escalations. Switch it right here with one click." /></th>
            <th style={thStyle}>Mailbox<InfoTip text="Whether IEMAS watches this person's mailbox, and whether the last connection test worked. Manage mailboxes on the Mailboxes tab." /></th>
            <th style={thStyle}>PC<InfoTip text="Their Windows Agent: connected now, offline, or not installed yet. Manage PCs on the PCs tab." /></th>
            <th style={thStyle}></th>
          </tr>
        </thead>
        <tbody>
          {employees.map((emp) => editingId === emp.id ? (
            <tr key={emp.id} style={{ background: "var(--color-surface)" }}>
              <td style={tdStyle} colSpan={8}>
                <div style={{ display: "flex", gap: 12, flexWrap: "wrap", alignItems: "end" }}>
                  <div>
                    <label><TipLabel tip="The person's name as it should appear in pop-ups and reports.">Full name</TipLabel></label><br />
                    <input value={editForm.fullName} onChange={(e) => setEditForm({ ...editForm, fullName: e.target.value })} required />
                  </div>
                  <div>
                    <label><TipLabel tip="Their work email address.">Email</TipLabel></label><br />
                    <input type="email" value={editForm.email} onChange={(e) => setEditForm({ ...editForm, email: e.target.value })} required />
                  </div>
                  <div>
                    <label><TipLabel tip="Their department. The department's manager can be an escalation recipient.">Department</TipLabel></label><br />
                    <select value={editForm.departmentId} onChange={(e) => setEditForm({ ...editForm, departmentId: e.target.value })}>
                      <option value="">—</option>
                      {departments.map((d) => (
                        <option key={d.id} value={d.id}>{d.name}</option>
                      ))}
                    </select>
                  </div>
                  <div>
                    <label><TipLabel tip="Their direct supervisor. Usually the first person told when one of their Cases is escalated.">Supervisor</TipLabel></label><br />
                    <select value={editForm.supervisorEmployeeId} onChange={(e) => setEditForm({ ...editForm, supervisorEmployeeId: e.target.value })}>
                      <option value="">—</option>
                      {employees
                        .filter((o) => o.id !== emp.id && ((o.isManagement && o.isActive) || o.id === editForm.supervisorEmployeeId))
                        .map((o) => (
                          <option key={o.id} value={o.id}>
                            {o.fullName}{o.isActive ? "" : " (inactive)"}{o.isManagement ? "" : " (not a Supervisor: switch their Role first)"}
                          </option>
                        ))}
                    </select>
                  </div>
                  <div>
                    <label>
                      <input type="checkbox" checked={editForm.isActive} onChange={(e) => setEditForm({ ...editForm, isActive: e.target.checked })} />{" "}
                      Active
                      <InfoTip text="Untick when someone leaves. Their history stays; they get no new work." />
                    </label>
                  </div>
                  <div>
                    <label>
                      <TipLabel tip="Agent: handles customer email, mailbox read, PC gets pop-ups. Supervisor: only receives escalations and notifications; mailbox not read.">Role</TipLabel>
                    </label><br />
                    <select value={editForm.isManagement ? "supervisor" : "agent"} onChange={(e) => setEditForm({ ...editForm, isManagement: e.target.value === "supervisor" })}>
                      <option value="agent">Agent</option>
                      <option value="supervisor">Supervisor</option>
                    </select>
                  </div>
                </div>
                <p style={{ color: "var(--color-text-muted)", fontSize: 12, margin: "8px 0 0" }}>
                  The resolved manager comes from the department's manager. Changing the supervisor affects who gets escalations for this employee's Cases.
                </p>
                <div style={{ display: "flex", gap: 8, marginTop: 12 }}>
                  <button className="btn-primary" disabled={saving} onClick={() => saveEdit(emp)}>{saving ? "Saving..." : "Save"}</button>
                  <button disabled={saving} onClick={() => setEditingId(null)}>Cancel</button>
                </div>
              </td>
            </tr>
          ) : (
            <tr key={emp.id}>
              <td style={tdStyle}>{emp.fullName}{emp.isManagement && <span style={{ marginLeft: 6, fontSize: 11, color: "var(--color-text-muted)", fontWeight: 700 }}>SUPERVISOR</span>}{!emp.isActive && <span style={{ marginLeft: 6, fontSize: 11, color: "var(--color-danger)", fontWeight: 700 }}>INACTIVE</span>}</td>
              <td style={tdStyle}>{emp.email}</td>
              <td style={tdStyle}>{emp.departmentName ?? "—"}</td>
              <td style={tdStyle}>{emp.supervisorEmployeeName ?? "—"}{emp.supervisorEmployeeId && employees.find((o) => o.id === emp.supervisorEmployeeId)?.isManagement === false && (
                <div style={{ fontSize: 12, color: "var(--color-danger)" }}>Not a Supervisor role yet: switch their Role below</div>
              )}{emp.managerEmployeeName && <div style={{ fontSize: 12, color: "var(--color-text-muted)" }}>Manager: {emp.managerEmployeeName}</div>}</td>
              <td style={tdStyle}>{roleCell(emp)}</td>
              <td style={tdStyle}>{mailboxCell(emp)}</td>
              <td style={tdStyle}>{pcCell(emp)}</td>
              <td style={{ ...tdStyle, minWidth: 210 }}>
                <div style={{ display: "flex", gap: 6, flexWrap: "wrap" }}>
                  <button className="btn-primary" onClick={() => setWizardId(emp.id)} disabled={!emp.isActive} data-tip="Guided setup: check the mailbox, the PC and a practice run for an agent, or a test escalation email for a supervisor.">Set up</button>
                  <button onClick={() => startEdit(emp)} disabled={editingId !== null} data-tip="Change name, email, department or supervisor.">Edit</button>
                  <button onClick={() => handleToggleActive(emp)} style={{ minWidth: 80 }} data-tip="Deactivate someone who left: they get no new work, history is kept. Activate brings them back.">
                    {emp.isActive ? "Deactivate" : "Activate"}
                  </button>
                  <button
                    onClick={() => handleTestEscalation(emp)}
                    disabled={!emp.supervisorEmployeeName}
                    data-tip={emp.supervisorEmployeeName
                      ? `Send a sample escalation email, marked [TEST], to ${emp.supervisorEmployeeName}. Checks that escalations for this employee reach their supervisor.`
                      : "Set a supervisor first: level-1 escalations go to the supervisor."}
                  >
                    Test escalation
                  </button>
                  <button
                    onClick={() => handlePracticeInquiry(emp)}
                    disabled={!emp.isActive || emp.isManagement}
                    data-tip="Send a sample customer inquiry to this person's mailbox so they can see the pop-up, reminder, warning and escalation on their PC within about 10 minutes. A supervisor is never emailed."
                  >
                    Practice inquiry
                  </button>
                  <button
                    className="btn-danger"
                    disabled={emp.isActive}
                    title={emp.isActive ? "Deactivate this employee before deleting" : "Permanently delete this employee"}
                    onClick={() => handleDelete(emp)}
                  >
                    Delete
                  </button>
                </div>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

interface EditForm {
  fullName: string;
  email: string;
  isActive: boolean;
  departmentId: string;
  supervisorEmployeeId: string;
  isManagement: boolean;
}

const emptyEditForm: EditForm = { fullName: "", email: "", isActive: true, departmentId: "", supervisorEmployeeId: "", isManagement: false };

const thStyle: React.CSSProperties = { textAlign: "left" };
const tdStyle: React.CSSProperties = {};
