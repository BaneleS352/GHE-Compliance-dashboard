import { lazy, Suspense } from "react";
import type { Declaration, Screen } from "@/types/declaration";

const NewDeclarationScreen = lazy(() => import("@/app/pages/NewDeclarationScreen").then((module) => ({ default: module.NewDeclarationScreen })));
const MyDeclarationsScreen = lazy(() => import("@/app/pages/MyDeclarationsScreen").then((module) => ({ default: module.MyDeclarationsScreen })));
const ApproverDashboard = lazy(() => import("@/app/pages/ApproverDashboard").then((module) => ({ default: module.ApproverDashboard })));
const ApprovalQueue = lazy(() => import("@/app/pages/ApprovalQueue").then((module) => ({ default: module.ApprovalQueue })));
const ApprovalDetail = lazy(() => import("@/app/pages/ApprovalDetail").then((module) => ({ default: module.ApprovalDetail })));
const AdminDashboard = lazy(() => import("@/app/pages/admin/AdminDashboard").then((module) => ({ default: module.AdminDashboard })));
const AdminUsers = lazy(() => import("@/app/pages/admin/AdminUsers").then((module) => ({ default: module.AdminUsers })));
const AdminWorkflows = lazy(() => import("@/app/pages/admin/AdminWorkflows").then((module) => ({ default: module.AdminWorkflows })));
const AdminConfig = lazy(() => import("@/app/pages/admin/AdminConfig").then((module) => ({ default: module.AdminConfig })));
const AdminReports = lazy(() => import("@/app/pages/admin/AdminReports").then((module) => ({ default: module.AdminReports })));
const AdminApprovalOptions = lazy(() => import("@/app/pages/admin/AdminApprovalOptions").then((module) => ({ default: module.AdminApprovalOptions })));

interface AppScreenRendererProps {
  screen: Screen;
  editingDraft: Declaration | null;
  selectedDeclaration: Declaration | null;
  showSubmittedView: boolean;
  submittedData: Declaration | null;
  onNavigate: (screen: Screen) => void;
  onSubmitSuccess: (data: Declaration) => void;
  onDraftSaved: () => void;
  onEditDraft: (declaration: Declaration) => void;
  onReview: (declaration: Declaration) => void;
  onBackFromApproval: () => void;
  onBackFromSubmitted: () => void;
}

export function AppScreenRenderer({
  screen, editingDraft, selectedDeclaration, showSubmittedView, submittedData,
  onNavigate, onSubmitSuccess, onDraftSaved, onEditDraft, onReview, onBackFromApproval, onBackFromSubmitted,
}: AppScreenRendererProps) {
  const content = (() => {
    if (screen === "new-declaration" && !showSubmittedView) {
      return <NewDeclarationScreen onSubmitSuccess={onSubmitSuccess} onDraftSaved={onDraftSaved} draft={editingDraft} />;
    }
    if (screen === "new-declaration" && showSubmittedView && submittedData) {
      return <ApprovalDetail declaration={submittedData} onBack={onBackFromSubmitted} readOnly />;
    }
    if (screen === "my-declarations") return <MyDeclarationsScreen onEditDraft={onEditDraft} />;
    if (screen === "approver-dashboard") return <ApproverDashboard onNavigate={onNavigate} onReview={onReview} />;
    if (screen === "approval-queue") return <ApprovalQueue onReview={onReview} />;
    if (screen === "approval-detail") {
      return selectedDeclaration
        ? <ApprovalDetail declaration={selectedDeclaration} onBack={onBackFromApproval} />
        : <MissingDeclarationSelection onBack={onBackFromApproval} />;
    }
    if (screen === "admin-dashboard") return <AdminDashboard onNavigate={onNavigate} />;
    if (screen === "admin-users") return <AdminUsers />;
    if (screen === "admin-workflows") return <AdminWorkflows />;
    if (screen === "admin-config") return <AdminConfig />;
    if (screen === "admin-reports") return <AdminReports />;
    if (screen === "admin-approval-options") return <AdminApprovalOptions />;
    return null;
  })();

  return <Suspense fallback={<div role="status" className="flex min-h-40 items-center justify-center text-sm text-muted-foreground">Loading page…</div>}>{content}</Suspense>;
}

function MissingDeclarationSelection({ onBack }: { onBack: () => void }) {
  return (
    <div className="mx-auto mt-10 max-w-md rounded-2xl border border-slate-200 bg-white p-6 text-center shadow-sm">
      <p className="text-sm font-semibold text-foreground">No declaration selected</p>
      <p className="mt-1 text-sm text-muted-foreground">
        Choose a declaration from the approval queue to review it.
      </p>
      <button
        type="button"
        onClick={onBack}
        className="mt-4 h-9 rounded-xl border border-slate-200 bg-white px-3.5 text-sm font-semibold shadow-sm transition-colors hover:bg-muted/50"
      >
        Back to Approval Queue
      </button>
    </div>
  );
}
