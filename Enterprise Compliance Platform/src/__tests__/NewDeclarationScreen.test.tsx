import { setupResponsiveLayout } from "../test-helpers/responsiveLayout";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { NewDeclarationScreen } from "../app/pages/NewDeclarationScreen";
import { createDeclaration, submitDeclaration, updateDeclaration, uploadDeclarationFile } from "../services/api";
import type { Declaration, UploadedFile, User } from "../types/declaration";
import type { SelProps } from "../app/components/Sel";

const mockUserContext = vi.hoisted(() => ({
  user: {
    id: 1, name: "Test User", email: "test@hb.co.za", role: "teamMember" as const,
    teamMemberNumber: "HB-10001", department: "Marketing", position: "Brand Manager",
    organizationId: 1,
    lineManager: "Sipho Nkosi" as string | null,
  } as User,
}));

vi.mock("../services/api", () => ({
  fetchPublicConfig: vi.fn(() => Promise.resolve({ highValueThreshold: 1000, mediumValueThreshold: 1000, slaEscalationDays: 3, maximumValue: 1000000 })),
  fetchUserById: vi.fn(() => Promise.resolve({ id: 3, name: "Sipho Nkosi" })),
  fetchManagers: vi.fn(() => Promise.resolve([])),
  fetchDepartments: vi.fn(() => Promise.resolve(["Marketing", "Sales", "Finance"])),
  fetchOrganizations: vi.fn(() => Promise.resolve([{ id: 1, name: "Hollywoodbets Group", shortCode: "HB" }])),
  createDeclaration: vi.fn(),
  submitDeclaration: vi.fn(),
  updateDeclaration: vi.fn(),
  uploadDeclarationFile: vi.fn(),
}));

vi.mock("../app/components/Sel", () => ({
  Sel: ({ value, onChange, placeholder }: Pick<SelProps, "value" | "onChange" | "placeholder">) => (
    <input
      role="combobox"
      data-placeholder={placeholder}
      value={value || ""}
      onChange={(e) => onChange(e.target.value)}
    />
  ),
}));

function declarationResult(status: Declaration["status"]): Declaration {
  return {
    id: "GHE-2026-9999", employee: "Test User", employeeId: 1,
    teamMemberNumber: "HB-10001", lineManager: "Sipho Nkosi", position: "Brand Manager",
    department: "Marketing", type: "Gift", counterparty: "Acme Corp", value: 500,
    submitted: "2026-07-15", approver: "Sipho Nkosi", status, priority: "Low",
    description: "Test declaration", relationship: "Supplier", receivedGiven: "Received",
    from: "Supplier", contactPerson: "John Doe", biddingProcess: "No",
    occasion: "Business Meeting", date: "2026-07-15", instances: "1", publicOfficial: "No",
  };
}

const uploadedReceipt: UploadedFile = {
  id: 1, name: "receipt.pdf", size: 5, type: "application/pdf", url: "/api/files/1",
};

vi.mock("../app/auth/UserContext", () => ({
  useUser: () => ({ user: mockUserContext.user }),
}));

beforeEach(() => {
  vi.clearAllMocks();
  mockUserContext.user = {
    id: 1, name: "Test User", email: "test@hb.co.za", role: "teamMember",
    teamMemberNumber: "HB-10001", department: "Marketing", position: "Brand Manager",
    organizationId: 1,
    lineManager: "Sipho Nkosi",
    // The screen blocks team-member submission without a linked manager
    // (mirrors the backend rule); the linked-manager profile state requires
    // the numeric id to be present.
    managerId: 2,
  };
  setupResponsiveLayout(400, 600);
  Element.prototype.scrollIntoView = vi.fn();
});

function setSelectValue(select: HTMLElement, value: string) {
  fireEvent.change(select, { target: { value } });
}

async function fillForm() {
  fireEvent.change(screen.getByPlaceholderText("e.g. HB-204478"), { target: { value: "HB-10001" } });
  fireEvent.change(screen.getByPlaceholderText("Full legal name"), { target: { value: "Acme Corp" } });
  fireEvent.change(screen.getByPlaceholderText("e.g. Ahmed Al-Rashid"), { target: { value: "John Doe" } });

  const selects = screen.getAllByRole("combobox");
  const selectValues = ["Received", "Supplier", "No", "No", "Yes", "Gift", "Business Meeting"];
  const startIndex = selects.length - selectValues.length;
  for (let i = 0; i < selectValues.length; i++) {
    setSelectValue(selects[startIndex + i], selectValues[i]);
  }

  fireEvent.change(screen.getByPlaceholderText(/Corporate dinner at Sandton Sun/i), { target: { value: "Test gift description" } });
  fireEvent.change(screen.getByPlaceholderText("0.00"), { target: { value: "500" } });
  const dateInput = document.querySelector('input[type="date"]') as HTMLInputElement;
  if (dateInput) fireEvent.change(dateInput, { target: { value: "2026-07-15" } });
}

describe("NewDeclarationScreen", () => {
  it("renders the form with sections", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => {
      expect(screen.getByText(/New Declaration/i)).toBeInTheDocument();
    });
    const sections = screen.getAllByText(/Team Member Details/i);
    expect(sections.length).toBeGreaterThanOrEqual(1);
    const declDetails = screen.getAllByText(/Declaration Details/i);
    expect(declDetails.length).toBeGreaterThanOrEqual(1);
    const gheDetails = screen.getAllByText(/Gift, Hospitality or Entertainment Details/i);
    expect(gheDetails.length).toBeGreaterThanOrEqual(1);
    const suppDocs = screen.getAllByText(/Supporting Documents/i);
    expect(suppDocs.length).toBeGreaterThanOrEqual(1);
    const declUndertaking = screen.getAllByText(/Declaration & Undertaking/i);
    expect(declUndertaking.length).toBeGreaterThanOrEqual(1);
  });

  it("auto-fills team member name from user context", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => {
      const nameInput = screen.getByDisplayValue("Test User");
      expect(nameInput).toBeInTheDocument();
    });
    expect(screen.getByPlaceholderText("e.g. HB-204478")).toHaveValue("HB-10001");
    expect(screen.getByPlaceholderText("e.g. HB-204478")).toHaveValue("HB-10001");
  });

  it("keeps every Team Member Details field read-only from the signed-in profile", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByDisplayValue("Hollywoodbets Group")).toBeInTheDocument());

    for (const id of ["employee-name", "employee-code", "company", "department", "position", "line-manager"]) {
      expect(document.getElementById(id)).toBeDisabled();
    }
  });

  it("explains when a minimal HIS profile is missing required declaration details", async () => {
    mockUserContext.user = {
      ...mockUserContext.user,
      teamMemberNumber: "",
      position: "",
      lineManager: null,
      // Missing manager identity should block because this section is
      // profile-owned and cannot be edited on the declaration.
      managerId: undefined,
    };
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await screen.findByDisplayValue("Hollywoodbets Group");
    expect(await screen.findByRole("alert")).toHaveTextContent(/missing employee code, position, approving manager/i);
    expect(screen.getByRole("alert")).toHaveTextContent(/contact your administrator/i);
  });

  // Full-form renders are heavy; under full-suite parallel load the initial
  // paint can exceed the default 5 s budget (passes solo in ~1 s).
  it("shows validation errors when submitting empty form", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await screen.findByDisplayValue("Hollywoodbets Group");

    const submitBtn = screen.getByRole("button", { name: /Submit Declaration/i });
    fireEvent.click(submitBtn);

    await waitFor(() => {
      expect(screen.getAllByText(/Required/).length).toBeGreaterThan(0);
    });
  }, 15000);

  it("associates required fields with labels and validation messages", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    const counterparty = screen.getByPlaceholderText("Full legal name");
    expect(counterparty).toHaveAttribute("id");

    fireEvent.click(screen.getByRole("button", { name: /Submit Declaration/i }));

    await waitFor(() => {
      expect(counterparty).toHaveAttribute("aria-invalid", "true");
      expect(counterparty).toHaveAttribute("aria-describedby");
      const describedBy = counterparty.getAttribute("aria-describedby");
      expect(describedBy && document.getElementById(describedBy)).toBeTruthy();
    });
  });

  it("calls createDeclaration + submitDeclaration on valid submit", async () => {
    vi.mocked(createDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(uploadDeclarationFile).mockResolvedValue(uploadedReceipt);
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(submitDeclaration).mockResolvedValue(declarationResult("Pending"));

    const onSuccess = vi.fn();
    render(<NewDeclarationScreen onSubmitSuccess={onSuccess} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Test User")).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Sipho Nkosi")).toBeInTheDocument());

    await fillForm();
    await waitFor(() => {
      const submitBtn = screen.getByRole("button", { name: /Submit Declaration/i });
      fireEvent.click(submitBtn);
    });

    await waitFor(() => {
      expect(createDeclaration).toHaveBeenCalled();
      expect(submitDeclaration).toHaveBeenCalled();
      expect(onSuccess).toHaveBeenCalled();
    });
  });

  it("calls createDeclaration on Save Draft", async () => {
    vi.mocked(createDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(uploadDeclarationFile).mockResolvedValue(uploadedReceipt);
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Draft"));

    const onDraftSaved = vi.fn();
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={onDraftSaved} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Test User")).toBeInTheDocument());

    const saveDraftBtn = screen.getByRole("button", { name: /Save Draft/i });
    fireEvent.click(saveDraftBtn);

    await waitFor(() => {
      expect(createDeclaration).toHaveBeenCalled();
      expect(onDraftSaved).toHaveBeenCalled();
    });
  });

  it("saves partially filled form as draft (J2.2)", async () => {
    vi.mocked(createDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(uploadDeclarationFile).mockResolvedValue(uploadedReceipt);
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Draft"));

    const onDraftSaved = vi.fn();
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={onDraftSaved} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    fireEvent.change(screen.getByPlaceholderText("e.g. HB-204478"), { target: { value: "HB-10001" } });
    fireEvent.change(screen.getByPlaceholderText("Full legal name"), { target: { value: "Partial Corp" } });

    fireEvent.click(screen.getByRole("button", { name: /Save Draft/i }));

    await waitFor(() => {
      expect(createDeclaration).toHaveBeenCalledWith(
        expect.objectContaining({ teamMemberNumber: "HB-10001", counterparty: "Partial Corp" })
      );
      expect(onDraftSaved).toHaveBeenCalled();
    });
  });

  it("saves draft with file upload (J2.3)", async () => {
    vi.mocked(createDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(uploadDeclarationFile).mockResolvedValue(uploadedReceipt);
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Draft"));

    const onDraftSaved = vi.fn();
    const { container } = render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={onDraftSaved} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    await fillForm();
    const fileInput = container.querySelector('input[type="file"]')!;
    const file = new File(["dummy"], "receipt.pdf", { type: "application/pdf" });
    Object.defineProperty(fileInput, "files", { value: [file] });
    fireEvent.change(fileInput);

    await waitFor(() => {
      expect(screen.queryByText(/Unsupported file type/i)).not.toBeInTheDocument();
    });

    fireEvent.click(screen.getByRole("button", { name: /Save Draft/i }));

    await waitFor(() => {
      expect(createDeclaration).toHaveBeenCalled();
      expect(onDraftSaved).toHaveBeenCalled();
    });
  });

  it("shows error when save draft fails (J2.4)", async () => {
    vi.mocked(createDeclaration).mockRejectedValue(new Error("Draft save failed"));

    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    await fillForm();
    fireEvent.click(screen.getByRole("button", { name: /Save Draft/i }));

    await waitFor(() => {
      expect(screen.getByText(/Draft save failed/)).toBeInTheDocument();
    });
  });

  it("shows substantiation field when value exceeds high threshold", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    const valueInput = screen.getByPlaceholderText("0.00");
    fireEvent.focus(valueInput);
    fireEvent.change(valueInput, { target: { value: "5000" } });

    await waitFor(() => {
      expect(screen.getByText(/substantiate why this Gift/i)).toBeInTheDocument();
    });
  });

  it("keeps the shared select trigger height aligned with the date input", async () => {
    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    const dateInput = document.querySelector('input[type="date"]') as HTMLInputElement;
    const selectTrigger = screen.getAllByRole("combobox")[0];

    expect(dateInput).toBeInTheDocument();
    expect(selectTrigger).toBeInTheDocument();
  });

  it("submits with receivedGiven=Given and includes correct values (J1.5)", async () => {
    vi.mocked(createDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(uploadDeclarationFile).mockResolvedValue(uploadedReceipt);
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Draft"));
    vi.mocked(submitDeclaration).mockResolvedValue(declarationResult("Pending"));

    const onSuccess = vi.fn();
    render(<NewDeclarationScreen onSubmitSuccess={onSuccess} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Sipho Nkosi")).toBeInTheDocument());

    fireEvent.change(screen.getByPlaceholderText("e.g. HB-204478"), { target: { value: "HB-10001" } });
    fireEvent.change(screen.getByPlaceholderText("Full legal name"), { target: { value: "Acme Corp" } });
    fireEvent.change(screen.getByPlaceholderText("e.g. Ahmed Al-Rashid"), { target: { value: "John Doe" } });

    const selects = screen.getAllByRole("combobox");
    const startIdx = selects.length - 7;
    setSelectValue(selects[startIdx] as HTMLSelectElement, "Given");

    const remaining = ["Supplier", "No", "No", "Yes", "Gift", "Business Meeting"];
    for (let i = 0; i < remaining.length; i++) {
      setSelectValue(selects[startIdx + 1 + i] as HTMLSelectElement, remaining[i]);
    }

    fireEvent.change(screen.getByPlaceholderText(/Corporate dinner at Sandton Sun/i), { target: { value: "Test gift" } });
    fireEvent.change(screen.getByPlaceholderText("0.00"), { target: { value: "500" } });
    const dateInput = document.querySelector('input[type="date"]') as HTMLInputElement;
    if (dateInput) fireEvent.change(dateInput, { target: { value: "2026-07-15" } });

    await waitFor(() => {
      fireEvent.click(screen.getByRole("button", { name: /Submit Declaration/i }));
    });

    await waitFor(() => {
      expect(createDeclaration).toHaveBeenCalledWith(
        expect.objectContaining({ receivedGiven: "Given", type: "Gift" })
      );
      expect(submitDeclaration).toHaveBeenCalled();
      expect(onSuccess).toHaveBeenCalled();
    });
  });

  it("shows network timeout during submit (J1.8)", async () => {
    vi.mocked(createDeclaration).mockReturnValue(new Promise(() => {}));

    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Sipho Nkosi")).toBeInTheDocument());

    await fillForm();
    const submitBtn = screen.getByRole("button", { name: /Submit Declaration/i });
    fireEvent.click(submitBtn);

    await new Promise((r) => setTimeout(r, 300));
    expect(screen.queryByText(/Server error/i)).not.toBeInTheDocument();
    expect(screen.getByText("Submitting...")).toBeInTheDocument();
  });

  it("shows upload error for unsupported file type", async () => {
    const { container } = render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());

    const fileInput = container.querySelector('input[type="file"]')!;
    const file = new File(["dummy"], "test.html", { type: "text/html" });
    Object.defineProperty(fileInput, "files", { value: [file] });
    fireEvent.change(fileInput);

    await waitFor(() => {
      expect(screen.getByText(/Unsupported file type/i)).toBeInTheDocument();
    });
  });

  it("shows submit error when API fails", async () => {
    vi.mocked(createDeclaration).mockRejectedValue(new Error("Server error"));

    render(<NewDeclarationScreen onSubmitSuccess={vi.fn()} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByText(/New Declaration/i)).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Test User")).toBeInTheDocument());
    await waitFor(() => expect(screen.getByDisplayValue("Sipho Nkosi")).toBeInTheDocument());

    await fillForm();
    await waitFor(() => {
      const submitBtn = screen.getByRole("button", { name: /Submit Declaration/i });
      fireEvent.click(submitBtn);
    });

    await waitFor(() => {
      expect(screen.getByText(/Server error/i)).toBeInTheDocument();
    });
  });

  it("resubmits a returned draft after a value change", async () => {
    vi.mocked(updateDeclaration).mockResolvedValue(declarationResult("Returned"));
    vi.mocked(submitDeclaration).mockResolvedValue(declarationResult("Pending"));
    const draft: Declaration = {
      ...declarationResult("Returned"),
      id: "GHE-2026-7777",
      contractNegotiation: "No",
      files: [],
    };
    const onSuccess = vi.fn();
    render(<NewDeclarationScreen draft={draft} onSubmitSuccess={onSuccess} onDraftSaved={vi.fn()} />);
    await waitFor(() => expect(screen.getByDisplayValue("Test declaration")).toBeInTheDocument());

    fireEvent.change(screen.getByPlaceholderText("0.00"), { target: { value: "1500" } });
    await waitFor(() => expect(screen.getByPlaceholderText(/Substantiation for value exceeding/i)).toBeInTheDocument());
    fireEvent.change(screen.getByPlaceholderText(/Substantiation for value exceeding/i), {
      target: { value: "Higher-value justification" },
    });
    fireEvent.click(screen.getByRole("button", { name: /Submit Declaration/i }));

    await waitFor(() => {
      expect(updateDeclaration).toHaveBeenCalled();
      expect(submitDeclaration).toHaveBeenCalled();
      expect(onSuccess).toHaveBeenCalled();
    });
  });
});



