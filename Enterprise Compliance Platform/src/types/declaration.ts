export type Screen =
  | "landing"
  | "login"
  | "new-declaration"
  | "my-declarations"
  | "approver-dashboard"
  | "approval-queue"
  | "approval-detail"
  | "admin-dashboard"
  | "admin-users"
  | "admin-workflows"
  | "admin-config"
  | "admin-reports"
  | "admin-approval-options";

// Domain vocabularies: the authoritative cross-language contract is
// contracts/domain-vocabulary.json (asserted by domainVocabulary.test.ts and
// the ASP.NET DomainVocabularyContractTests). Never retype these lists.
export const USER_ROLES = ["teamMember", "approver", "admin"] as const;
export type Role = (typeof USER_ROLES)[number];

export const DECLARATION_STATUSES = [
  "Draft", "Pending", "Approved", "Declined", "Escalated", "Returned",
] as const;
export type StatusType = (typeof DECLARATION_STATUSES)[number];

export const DECLARATION_TYPES = ["Gift", "Hospitality", "Entertainment"] as const;
export type DeclarationTypeValue = (typeof DECLARATION_TYPES)[number];

export const WORKFLOW_STEP_STATUSES = [
  "pending", "approved", "declined", "returned", "skipped",
] as const;

export type ApprovalDecision =
  | "return"
  | "accept"
  | "org"
  | "foundation"
  | "decline"
  | null;

export interface User {
  id: number;
  name: string;
  email: string;
  role: Role;
  isAdmin?: boolean;
  isApprover?: boolean;
  isActive?: boolean;
  teamMemberNumber: string;
  department: string;
  position: string;
  lineManager: string | null;
  managerId?: number | null;
  organizationId?: number | null;
  staffBranchCode?: string | null;
  employmentStatus?: string | null;
  employmentType?: string | null;
  staffProfileSyncedAt?: string | null;
  staffTerminationDate?: string | null;
}

export interface Declaration {
  id: string;
  employee: string;
  employeeId: number | null;
  department: string;
  type: string;
  counterparty: string;
  value: number;
  submitted: string;
  approver: string;
  approverId?: number | null;
  status: StatusType;
  priority: "High" | "Medium" | "Low";
  description: string;
  relationship: string;
  teamMemberNumber: string;
  lineManager: string;
  position: string;
  receivedGiven: string;
  from: string;
  contactPerson: string;
  biddingProcess: string;
  contractNegotiation?: string;
  occasion: string;
  date: string;
  instances: string;
  publicOfficial: string;
  company?: string;
  team?: string;
  substantiation?: string;
  files?: UploadedFile[];
  organizationId?: number | null;
  workflowSteps?: WorkflowStep[];
}

export interface WorkflowStep {
  order: number;
  role: "lineManager" | "hr";
  assignee: number | null;
  assigneeName: string;
  label: string;
  status: "pending" | "approved" | "declined" | "returned";
  decision: ApprovalDecision;
  notes: string;
  decidedAt: string | null;
  decidedById: number | null;
  decidedByName: string | null;
}

export interface WorkflowInstance {
  declarationId: string;
  steps: WorkflowStep[];
}

export interface WorkflowRule {
  id: number;
  name: string;
  condition: string;
  priority: number;
  steps: { order: number; role: "lineManager" | "hr"; label: string }[];
}

export interface NotificationTemplates {
  managerApproval: { subject: string; body: string };
  hrApproval: { subject: string; body: string };
  declarationReturned: { subject: string; body: string };
  declarationDeclined: { subject: string; body: string };
  declarationApproved: { subject: string; body: string };
}

export interface SystemConfig {
  highValueThreshold: number;
  mediumValueThreshold: number;
  slaEscalationDays: number;
  maxDeclarationsPerCounterparty: number;
  maximumValue: number;
  emailTemplate: string;
  notificationTemplates: string;
}

export interface UploadedFile {
  id?: number;
  name: string;
  size: number;
  type: string;
  url: string;
  data?: string;
}

export interface ComplianceTrendPoint {
  month: string;
  approved: number;
  declined: number;
}

export interface TypeBreakdownItem {
  name: string;
  value: number;
  color: string;
}
