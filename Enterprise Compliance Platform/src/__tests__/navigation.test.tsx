import { describe, expect, it } from "vitest";
import { render, screen } from "@testing-library/react";
import { AppScreenRenderer } from "../app/AppScreenRenderer";
import { canAccessScreen } from "../app/auth/authService";
import { navigationLinksFor } from "../app/navigation";
import { deniedNavigationTarget } from "../app/screenPolicy";
import type { Role, User } from "../types/declaration";

const ROLES: Role[] = ["teamMember", "approver", "admin"];

const userFor = (role: Role): User => ({
  id: 1,
  name: "Test User",
  email: "test@example.com",
  role,
  teamMemberNumber: "TM-1",
  department: "IT",
  position: "Engineer",
  lineManager: null,
});

const labelsFor = (role: Role) =>
  navigationLinksFor(role, userFor(role)).map((link) => link.label);

describe("navigation", () => {
  it("offers each role its complete set of primary destinations", () => {
    expect(labelsFor("teamMember")).toEqual(["New Declaration", "My Declarations"]);
    expect(labelsFor("approver")).toEqual([
      "Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports",
    ]);
    expect(labelsFor("admin")).toEqual([
      "Dashboard", "Users", "Workflows", "Config", "Reports", "Approval Options",
    ]);
  });

  it("never offers a destination the screen policy rejects", () => {
    for (const role of ROLES) {
      const user = userFor(role);
      for (const link of navigationLinksFor(role, user)) {
        expect(canAccessScreen(user, link.screen), `${role} -> ${link.screen}`).toBe(true);
      }
    }
  });

  it("does not repeat a destination or a label", () => {
    for (const role of ROLES) {
      const links = navigationLinksFor(role, userFor(role));
      expect(new Set(links.map((link) => link.screen)).size, role).toBe(links.length);
      expect(new Set(links.map((link) => link.label)).size, role).toBe(links.length);
    }
  });

  it("keeps the approval queue in the normal approver navigation", () => {
    expect(labelsFor("approver")).toContain("Approval Queue");
    expect(labelsFor("admin")).not.toContain("Approval Queue");
    expect(labelsFor("teamMember")).not.toContain("Approval Queue");
  });

  it("gives an effective team-member approver normal approver navigation", () => {
    const salaryManager = { ...userFor("teamMember"), isApprover: true };
    expect(salaryManager.role).toBe("teamMember");
    expect(navigationLinksFor(salaryManager.role, salaryManager).map((link) => link.label)).toEqual([
      "Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports",
    ]);
    expect(canAccessScreen(salaryManager, "approval-queue")).toBe(true);
  });

  it("keeps Admin view separate from normal approval navigation", () => {
    const admin = userFor("admin");
    expect(navigationLinksFor("admin", admin).map((link) => link.label)).not.toContain("Approval Queue");
    expect(navigationLinksFor("admin", admin).map((link) => link.label)).not.toContain("New Declaration");
  });

  it("sends a denied navigation to the user's own landing screen", () => {
    expect(deniedNavigationTarget(userFor("admin"))).toBe("admin-dashboard");
    expect(deniedNavigationTarget(userFor("approver"))).toBe("approver-dashboard");
    expect(deniedNavigationTarget(userFor("teamMember"))).toBe("new-declaration");
    expect(deniedNavigationTarget(null)).toBe("landing");
  });

  it("shows a recovery path instead of a blank page when no declaration is selected", () => {
    render(
      <AppScreenRenderer
        screen="approval-detail"
        editingDraft={null}
        selectedDeclaration={null}
        showSubmittedView={false}
        submittedData={null}
        onNavigate={() => {}}
        onSubmitSuccess={() => {}}
        onDraftSaved={() => {}}
        onEditDraft={() => {}}
        onReview={() => {}}
        onBackFromApproval={() => {}}
        onBackFromSubmitted={() => {}}
      />,
    );

    expect(screen.getByText("No declaration selected")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Back to Approval Queue" })).toBeInTheDocument();
  });
});
