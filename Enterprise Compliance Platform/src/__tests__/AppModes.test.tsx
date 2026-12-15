import { beforeEach, describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, within } from "@testing-library/react";
import type { User } from "../types/declaration";

const mocks = vi.hoisted(() => ({ useUser: vi.fn(), logout: vi.fn() }));

vi.mock("../app/auth/UserContext", () => ({
  UserProvider: ({ children }: { children: React.ReactNode }) => children,
  useUser: mocks.useUser,
}));

vi.mock("../app/AppScreenRenderer", () => ({
  AppScreenRenderer: ({ screen }: { screen: string }) => <div data-testid="active-screen">{screen}</div>,
}));

import App from "../app/App";

const codeAdmin: User = {
  id: 22680,
  name: "Code Based Admin",
  email: "code-admin@example.test",
  role: "teamMember",
  isAdmin: true,
  isApprover: false,
  teamMemberNumber: "22680",
  department: "IT",
  position: "Engineer",
  lineManager: null,
};

function sidebarLabels() {
  const sidebar = screen.getByRole("complementary");
  const section = sidebar.querySelector("nav p")?.textContent?.trim();
  const links = within(sidebar).getAllByRole("button")
    .map((button) => button.textContent?.trim())
    .filter((label) => label && label !== "Collapse navigation");
  return [section, ...links];
}

describe("Admin and Normal view modes", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.useUser.mockReturnValue({ user: codeAdmin, logout: mocks.logout });
  });

  it("switches a code based admin between distinct pages and navigation sets", async () => {
    render(<App />);

    expect(await screen.findByTestId("active-screen")).toHaveTextContent("new-declaration");
    expect(sidebarLabels()).toEqual(["Team Member", "New Declaration", "My Declarations"]);

    fireEvent.click(screen.getByRole("button", { name: "Switch to admin view" }));
    expect(screen.getByTestId("active-screen")).toHaveTextContent("admin-dashboard");
    expect(sidebarLabels()).toEqual([
      "Administrator", "Dashboard", "Users", "Workflows", "Config", "Reports", "Approval Options",
    ]);

    fireEvent.click(screen.getByRole("button", { name: "Switch to normal view" }));
    expect(screen.getByTestId("active-screen")).toHaveTextContent("new-declaration");
    expect(sidebarLabels()).toEqual(["Team Member", "New Declaration", "My Declarations"]);
  });
});
