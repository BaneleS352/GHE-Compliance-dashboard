import {
  Activity,
  BarChart3,
  CheckCircle2,
  CheckSquare,
  FileText,
  Gift,
  Home,
  Settings,
  Users,
} from "lucide-react";
import type { ComponentType } from "react";
import type { Role, Screen, User } from "@/types/declaration";
import { canAccessScreen } from "@/app/auth/authService";

export interface NavigationLink {
  screen: Screen;
  label: string;
  icon: ComponentType<{ size?: number; className?: string }>;
}

const TEAM_MEMBER_LINKS: NavigationLink[] = [
  { screen: "new-declaration", label: "New Declaration", icon: Gift },
  { screen: "my-declarations", label: "My Declarations", icon: FileText },
];

const APPROVER_LINKS: NavigationLink[] = [
  { screen: "approver-dashboard", label: "Dashboard", icon: Home },
  { screen: "new-declaration", label: "New Declaration", icon: Gift },
  { screen: "approval-queue", label: "Approval Queue", icon: CheckSquare },
  { screen: "my-declarations", label: "All Declarations", icon: FileText },
  { screen: "admin-reports", label: "Reports", icon: BarChart3 },
];

const ADMIN_LINKS: NavigationLink[] = [
  { screen: "admin-dashboard", label: "Dashboard", icon: Home },
  // The API lets admins decide workflow steps and the screen policy admits
  // them to the queue, so the queue must be reachable from the admin nav too.
  { screen: "approval-queue", label: "Approval Queue", icon: CheckSquare },
  { screen: "admin-users", label: "Users", icon: Users },
  { screen: "admin-workflows", label: "Workflows", icon: Activity },
  { screen: "admin-config", label: "Config", icon: Settings },
  { screen: "admin-reports", label: "Reports", icon: FileText },
  { screen: "admin-approval-options", label: "Approval Options", icon: CheckCircle2 },
];

/**
 * Primary destinations for a role. This is the single source for the sidebar
 * and the mobile bottom bar; when a user is known, entries the screen policy
 * rejects are dropped so the nav can never offer an inaccessible screen.
 */
export function navigationLinksFor(role: Role, user?: User | null): NavigationLink[] {
  const links =
    role === "admin" ? ADMIN_LINKS : role === "approver" ? APPROVER_LINKS : TEAM_MEMBER_LINKS;
  return links.filter((link) => !user || canAccessScreen(user, link.screen));
}
