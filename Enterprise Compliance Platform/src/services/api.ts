import { Declaration, ComplianceTrendPoint, TypeBreakdownItem, UploadedFile, User, SystemConfig, WorkflowRule, StatusType } from "@/types/declaration"
import { api } from "@/services/httpClient"
import type { RequestOptions } from "@/services/httpClient";

// ── Local employee authentication ────────────────────
export interface LocalAuthChallenge {
  challengeId: string;
  expiresAt?: string;
  emailHint?: string;
  message?: string;
}

export interface LocalAuthSession {
  accessToken: string;
}

export interface LocalAuthVerification extends Partial<LocalAuthSession> {
  enrollmentRequired?: boolean;
  enrollmentToken?: string;
}

export function startLocalEmployeeSignIn(employeeCode: string, password?: string): Promise<LocalAuthChallenge> {
  return api.post<LocalAuthChallenge>("/api/auth/local/start", { employeeCode, password }, { skipAuth: true });
}

export function verifyLocalEmployeeSignIn(challengeId: string, code: string): Promise<LocalAuthVerification> {
  return api.post<LocalAuthVerification>("/api/auth/local/verify", { challengeId, code }, { skipAuth: true });
}

export function enrollLocalEmployee(enrollmentToken: string, newPassword: string): Promise<LocalAuthSession> {
  return api.post<LocalAuthSession>("/api/auth/local/enroll", { enrollmentToken, newPassword }, { skipAuth: true });
}

export function startLocalEmployeePasswordReset(employeeCode: string): Promise<LocalAuthChallenge> {
  return api.post<LocalAuthChallenge>("/api/auth/local/forgot-password", { employeeCode }, { skipAuth: true });
}

export function resetLocalEmployeePassword(challengeId: string, code: string, newPassword: string): Promise<LocalAuthSession> {
  return api.post<LocalAuthSession>("/api/auth/local/forgot-password/verify", { challengeId, code, newPassword }, { skipAuth: true });
}

/** The declaration response contract returned by the backend. Keep mapping at this boundary. */
type DeclarationResponse = Declaration & {
  workflowSteps?: Declaration["workflowSteps"];
};

export async function fetchDeclarations(status?: string, search?: string, options?: RequestOptions): Promise<Declaration[]> {
  const params = new URLSearchParams();
  if (status) params.set("status", status);
  if (search) params.set("search", search);
  const qs = params.toString();
  const raw = await api.get<DeclarationResponse[]>(`/api/declarations${qs ? `?${qs}` : ""}`, options);
  return raw.map(mapDeclaration);
}

export async function fetchDeclarationById(id: string, options?: RequestOptions): Promise<Declaration> {
  const raw = await api.get<DeclarationResponse>(`/api/declarations/${id}`, options);
  return { ...mapDeclaration(raw), workflowSteps: raw.workflowSteps ?? [] };
}

export interface DeclarationAuditEvent {
  id: number;
  action: string;
  changedFields: string[];
  oldValues: Record<string, unknown> | null;
  newValues: Record<string, unknown> | null;
  actorUserId: number | null;
  actorName: string | null;
  createdAt: string;
}

export async function fetchDeclarationAudit(id: string, options?: RequestOptions): Promise<DeclarationAuditEvent[]> {
  return api.get<DeclarationAuditEvent[]>(`/api/declarations/${encodeURIComponent(id)}/audit`, options);
}

export async function createDeclaration(declaration: Partial<Declaration>): Promise<Declaration> {
  const raw = await api.post<DeclarationResponse>("/api/declarations", toApiDeclaration(declaration));
  return mapDeclaration(raw);
}

export async function updateDeclaration(id: string, data: Partial<Declaration>): Promise<Declaration> {
  const raw = await api.put<DeclarationResponse>(`/api/declarations/${id}`, toApiDeclaration(data as Declaration));
  return mapDeclaration(raw);
}

export async function updateDeclarationStatus(id: string, status: string): Promise<Declaration> {
  const raw = await api.patch<DeclarationResponse>(`/api/declarations/${id}/status`, { status });
  return mapDeclaration(raw);
}

export async function submitDeclaration(id: string): Promise<Declaration> {
  const raw = await api.patch<DeclarationResponse>(`/api/declarations/${id}/submit`);
  return mapDeclaration(raw);
}

export async function uploadDeclarationFile(file: File, declarationId: string): Promise<UploadedFile> {
  const formData = new FormData();
  formData.append("file", file);
  formData.append("declarationId", declarationId);
  return api.postForm<UploadedFile>("/api/files/upload", formData);
}
export interface DashboardStats {
  kpis: {
    total: number;
    pending: number;
    approved: number;
    declined: number;
    escalated: number;
    totalValue: number;
  };
  complianceTrend: ComplianceTrendPoint[];
  typeBreakdown: TypeBreakdownItem[];
}

export async function fetchDashboardStats(): Promise<DashboardStats> {
  return api.get<DashboardStats>("/api/declarations/stats");
}

function mapDeclaration(raw: DeclarationResponse): Declaration {
  return {
    id:                  raw.id,
    employee:            raw.employee,
    employeeId:          raw.employeeId,
    teamMemberNumber:    raw.teamMemberNumber,
    lineManager:         raw.lineManager,
    position:            raw.position,
    department:          raw.department,
    company:             raw.company,
    team:                raw.team,
    type:                raw.type,
    counterparty:        raw.counterparty,
    value:               raw.value,
    submitted:           raw.submitted,
    approver:            raw.approver,
    approverId:          raw.approverId,
    status:              raw.status,
    priority:            raw.priority,
    description:         raw.description,
    relationship:        raw.relationship,
    receivedGiven:       raw.receivedGiven,
    from:                raw.from,
    contactPerson:       raw.contactPerson,
    biddingProcess:      raw.biddingProcess,
    contractNegotiation: raw.contractNegotiation,
    occasion:            raw.occasion,
    date:                raw.date,
    instances:           raw.instances,
    publicOfficial:      raw.publicOfficial,
    substantiation:      raw.substantiation,
    files:               raw.files,
    organizationId:      raw.organizationId,
  };
}

// ── Admin: Users ─────────────────────────────────────
export type UserMutation = Pick<User, "name" | "email" | "role"> & Partial<Pick<User, "department" | "position" | "lineManager" | "isActive">> & {
  teamMemberNumber?: string;
  organizationId?: number | null;
};

export async function fetchUsers(search?: string, role?: string, options?: RequestOptions): Promise<User[]> {
  const params = new URLSearchParams();
  if (search) params.set("search", search);
  if (role) params.set("role", role);
  const qs = params.toString();
  return api.get<User[]>(`/api/admin/users${qs ? `?${qs}` : ""}`, options);
}

export async function fetchUserById(id: number, options?: RequestOptions): Promise<User> {
  return api.get<User>(`/api/users/${id}`, options);
}

export type Manager = Pick<User, "id" | "name" | "email" | "position" | "department">;

export async function fetchManagers(organizationId?: number, options?: RequestOptions): Promise<Manager[]> {
  const qs = organizationId !== undefined ? `?organizationId=${encodeURIComponent(organizationId)}` : "";
  return api.get<Manager[]>(`/api/users/managers${qs}`, options);
}

export async function fetchDepartments(organizationId?: number, options?: RequestOptions): Promise<string[]> {
  const qs = organizationId !== undefined ? `?organizationId=${encodeURIComponent(organizationId)}` : "";
  return api.get<string[]>(`/api/users/departments${qs}`, options);
}

export async function createUser(data: UserMutation): Promise<User> {
  return api.post<User>("/api/admin/users", data);
}

export async function updateUser(id: number, data: Partial<UserMutation>): Promise<User> {
  return api.put<User>(`/api/admin/users/${id}`, data);
}

export async function deleteUser(id: number): Promise<{ success?: boolean; message?: string }> {
  return api.del<{ success?: boolean; message?: string }>(`/api/admin/users/${id}`);
}

// ── Admin: Config ─────────────────────────────────────
export async function fetchConfig(options?: RequestOptions): Promise<SystemConfig> {
  return api.get<SystemConfig>("/api/admin/config", options);
}

export async function fetchPublicConfig(options?: RequestOptions): Promise<Pick<SystemConfig, "highValueThreshold" | "mediumValueThreshold" | "slaEscalationDays" | "maximumValue">> {
  return api.get("/api/admin/config/public", options);
}

export async function saveConfig(data: Partial<SystemConfig>): Promise<SystemConfig> {
  return api.put<SystemConfig>("/api/admin/config", data);
}

// ── Admin: Dashboard ──────────────────────────────────
export interface AdminDashboardStats {
  users: number;
  declarations: number;
  workflows: number;
  threshold: number;
}

export async function fetchAdminDashboard(): Promise<AdminDashboardStats> {
  return api.get<AdminDashboardStats>("/api/admin/dashboard");
}

// ── Admin: Workflow Rules ─────────────────────────────
export async function fetchWorkflowRules(options?: RequestOptions): Promise<WorkflowRule[]> {
  return api.get<WorkflowRule[]>("/api/admin/workflows/rules", options);
}

export type WorkflowRuleMutation = Omit<Partial<WorkflowRule>, "steps"> & { steps?: WorkflowRule["steps"] | string };

export async function createWorkflowRule(data: WorkflowRuleMutation): Promise<WorkflowRule> {
  return api.post<WorkflowRule>("/api/admin/workflows/rules", data);
}

export async function updateWorkflowRule(id: number, data: WorkflowRuleMutation): Promise<WorkflowRule> {
  return api.put<WorkflowRule>(`/api/admin/workflows/rules/${id}`, data);
}

export async function deleteWorkflowRule(id: number): Promise<{ success?: boolean; message?: string }> {
  return api.del<{ success?: boolean; message?: string }>(`/api/admin/workflows/rules/${id}`);
}

// ── Workflows ─────────────────────────────────────────
interface PendingWorkflowResponse {
  declaration: DeclarationResponse;
  [key: string]: unknown;
}

export async function fetchPendingWorkflows(): Promise<PendingWorkflowResponse[]> {
  const raw = await api.get<PendingWorkflowResponse[]>("/api/workflows/pending");
  return raw.map((item) => ({
    ...item,
    declaration: mapDeclaration(item.declaration),
  }));
}

export interface WorkflowStepResponse {
  order: number;
  role: string;
  assignee: number | null;
  assigneeName: string;
  label: string;
  status: string;
  decision: string | null;
  notes: string;
  decidedAt: string | null;
  decidedById?: number | null;
  decidedByName?: string | null;
}
export interface WorkflowInstanceResponse {
  declarationId: string;
  steps: WorkflowStepResponse[];
}
export interface WorkflowQueue {
  items: { declaration: Declaration; step: { label: string } | null }[];
  total: number;
}

// Authoritative approval queue: records and total from the same backend
// response, computed after organization scoping and actionable-step
// resolution. Badge and list must consume this — never recompute the total
// from declaration statuses.
export async function fetchWorkflowQueue(options?: RequestOptions): Promise<WorkflowQueue> {
  const raw = await api.get<{ items: Array<{ declaration: DeclarationResponse; step: { label: string } | null }>; total: number }>("/api/workflows/queue", options);
  return {
    items: raw.items.map((item) => ({
      ...item,
      declaration: mapDeclaration(item.declaration),
    })),
    total: raw.total,
  };
}

export async function fetchWorkflowInstance(declarationId: string, options?: RequestOptions): Promise<WorkflowInstanceResponse> {
  return api.get<WorkflowInstanceResponse>(`/api/workflows/instances/${declarationId}`, options);
}

export interface WorkflowApprovalResponse {
  status?: StatusType;
  newStatus?: StatusType;
}

export async function approveWorkflowStep(data: {
  declarationId: string;
  decision: string;
  notes?: string;
}): Promise<WorkflowApprovalResponse> {
  return api.post<WorkflowApprovalResponse>("/api/workflows/approve", data);
}

// ── Reports ───────────────────────────────────────────
export type ReportStatusBreakdown = Record<string, number>;
export interface ReportSlaRow { role: string; avg: number; min: number; max: number; count: number; }
export interface ReportCounterpartyRow { counterparty: string; count: number; totalValue: number; avgValue: number; }
export interface ReportHighValueRow { employee: string; lineManager?: string | null; value: number; type: string; counterparty?: string | null; }
export interface ReportListRow { department?: string | null; [key: string]: unknown; }

export async function fetchReportStatusBreakdown(params?: Record<string, string>): Promise<ReportStatusBreakdown> {
  return api.get<ReportStatusBreakdown>(`/api/reports/status-breakdown${params ? `?${new URLSearchParams(params)}` : ""}`);
}

export async function fetchReportSLA(params?: Record<string, string>): Promise<ReportSlaRow[]> {
  return api.get<ReportSlaRow[]>(`/api/reports/sla${params ? `?${new URLSearchParams(params)}` : ""}`);
}

export async function fetchReportCounterpartyConcentration(params?: Record<string, string>): Promise<ReportCounterpartyRow[]> {
  return api.get<ReportCounterpartyRow[]>(`/api/reports/counterparty-concentration${params ? `?${new URLSearchParams(params)}` : ""}`);
}

export async function fetchReportHighValue(): Promise<ReportHighValueRow[]> {
  return api.get<ReportHighValueRow[]>("/api/reports/high-value");
}

export async function fetchReportList(params?: Record<string, string>): Promise<ReportListRow[]> {
  return api.get<ReportListRow[]>(`/api/reports/list${params ? `?${new URLSearchParams(params)}` : ""}`);
}

// ── Approval Options ──────────────────────────────────
export interface ApprovalOption {
  id: string;
  value: string;
  label: string;
}

export async function fetchApprovalOptions(): Promise<ApprovalOption[]> {
  return api.get<ApprovalOption[]>("/api/admin/config/approval-options");
}
export async function createApprovalOption(data: ApprovalOption): Promise<ApprovalOption> {
  return api.post<ApprovalOption>("/api/admin/config/approval-options", data);
}
export async function updateApprovalOption(id: string, data: Omit<ApprovalOption, "id">): Promise<ApprovalOption> {
  return api.put<ApprovalOption>(`/api/admin/config/approval-options/${id}`, data);
}
export async function deleteApprovalOption(id: string): Promise<{ success?: boolean; message?: string }> {
  return api.del<{ success?: boolean; message?: string }>(`/api/admin/config/approval-options/${id}`);
}

// ── Organizations ─────────────────────────────────────
export interface Organization {
  id: number;
  name: string;
  shortCode: string;
}

export async function fetchOrganizations(options?: RequestOptions): Promise<Organization[]> {
  return api.get<Organization[]>("/api/users/organizations", options);
}

export async function fetchAdminOrganizations(options?: RequestOptions): Promise<Organization[]> {
  return api.get<Organization[]>("/api/admin/config/organizations", options);
}

export async function createOrganization(data: Omit<Organization, "id">): Promise<Organization> {
  return api.post<Organization>("/api/admin/config/organizations", data);
}

export async function updateOrganization(id: number, data: Omit<Organization, "id">): Promise<Organization> {
  return api.put<Organization>(`/api/admin/config/organizations/${id}`, data);
}

export async function deleteOrganization(id: number): Promise<{ success?: boolean; message?: string }> {
  return api.del<{ success?: boolean; message?: string }>(`/api/admin/config/organizations/${id}`);
}

function toApiDeclaration(declaration: Partial<Declaration>) {
  return {
    // Public references are server-assigned: never send an empty placeholder.
    ...(declaration.id ? { id: declaration.id } : {}),
    ...(declaration.employee !== undefined && { employee: declaration.employee }),
    ...(declaration.employeeId !== undefined && { employeeId: declaration.employeeId }),
    ...(declaration.teamMemberNumber !== undefined && { teamMemberNumber: declaration.teamMemberNumber }),
    ...(declaration.lineManager !== undefined && { lineManager: declaration.lineManager }),
    ...(declaration.position !== undefined && { position: declaration.position }),
    ...(declaration.department !== undefined && { department: declaration.department }),
    ...(declaration.company !== undefined && { company: declaration.company }),
    ...(declaration.team !== undefined && { team: declaration.team }),
    ...(declaration.type !== undefined && { type: declaration.type }),
    ...(declaration.counterparty !== undefined && { counterparty: declaration.counterparty }),
    ...(declaration.value !== undefined && { value: declaration.value }),
    ...(declaration.submitted !== undefined && { submitted: declaration.submitted }),
    ...(declaration.approver !== undefined && { approver: declaration.approver }),
    ...(declaration.approverId !== undefined && { approverId: declaration.approverId }),
    ...(declaration.status !== undefined && { status: declaration.status }),
    ...(declaration.priority !== undefined && { priority: declaration.priority }),
    ...(declaration.description !== undefined && { description: declaration.description }),
    ...(declaration.relationship !== undefined && { relationship: declaration.relationship }),
    ...(declaration.receivedGiven !== undefined && { receivedGiven: declaration.receivedGiven }),
    ...(declaration.from !== undefined && { from: declaration.from }),
    ...(declaration.contactPerson !== undefined && { contactPerson: declaration.contactPerson }),
    ...(declaration.biddingProcess !== undefined && { biddingProcess: declaration.biddingProcess }),
    ...(declaration.contractNegotiation !== undefined && { contractNegotiation: declaration.contractNegotiation }),
    ...(declaration.occasion !== undefined && { occasion: declaration.occasion }),
    ...(declaration.date !== undefined && { date: declaration.date }),
    ...(declaration.instances !== undefined && { instances: declaration.instances }),
    ...(declaration.publicOfficial !== undefined && { publicOfficial: declaration.publicOfficial }),
    ...(declaration.substantiation !== undefined && { substantiation: declaration.substantiation }),
    ...(declaration.files !== undefined && { files: declaration.files }),
    ...(declaration.organizationId !== undefined && { organizationId: declaration.organizationId }),
  };
}
