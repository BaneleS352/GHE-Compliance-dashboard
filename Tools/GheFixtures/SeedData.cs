namespace GheFixtures;

internal sealed record SeedOrganization(long Id, string Name, string ShortCode);

internal sealed record SeedUser(
    long Id,
    string Name,
    string Email,
    string Role,
    string TeamMemberNumber,
    string Department,
    string Position,
    long? ManagerId,
    long? OrganizationId);

internal sealed record SeedDeclaration(
    string Id,
    string Employee,
    long EmployeeId,
    string TeamMemberNumber,
    string? LineManager,
    string Position,
    string Department,
    string? Company,
    string? Team,
    string Type,
    string Counterparty,
    decimal Value,
    string Submitted,
    string? Approver,
    long? ApproverId,
    string Status,
    string Description,
    string Relationship,
    string ReceivedGiven,
    string FromField,
    string ContactPerson,
    string BiddingProcess,
    string? ContractNegotiation,
    string Occasion,
    string Date,
    string Instances,
    string PublicOfficial,
    string? Substantiation,
    long? OrganizationId);

internal sealed record SeedWorkflowRule(long Id, string Name, string Condition, int Priority);

internal sealed record SeedWorkflowRuleStep(long RuleId, int Order, string Role, string Label);

internal sealed record SeedStep(
    int Order,
    string Role,
    long? Assignee,
    string AssigneeName,
    string Label,
    string Status,
    string? Decision,
    string Notes,
    string? DecidedAt,
    long? DecidedById,
    string? DecidedByName);

internal sealed record SeedWorkflowInstance(string DeclarationId, IReadOnlyList<SeedStep> Steps);

internal sealed record SeedApprovalOption(string Id, string Value, string Label);

/// <summary>
/// Deterministic fixture data ported from <c>NodejsBackend/src/seed.ts</c>.
/// The values (including ids, statuses, and dates) are the browser-test
/// dataset; changing them changes what the Playwright suite observes.
/// </summary>
internal static class SeedData
{
    public static readonly SeedOrganization[] Organizations =
    [
        new(1, "Hollywoodbets Group", "HB"),
        new(2, "Naspers Limited", "NPN"),
        new(3, "Betsoftware", "BET"),
    ];

    public static readonly SeedUser[] Users =
    [
        new(1, "Nomvula Dlamini", "nomvula@hb.co.za", "teamMember", "HB-204478", "Marketing", "Senior Brand Manager", 3, 1),
        new(2, "Thabo Mokoena", "thabo@hb.co.za", "teamMember", "HB-187234", "Sales", "Sales Executive", 4, 1),
        new(3, "Sipho Nkosi", "sipho@hb.co.za", "teamMember", "HB-10001", "Marketing", "Line Manager", 4, 1),
        new(4, "Lindiwe Zulu", "lindiwe@hb.co.za", "approver", "HB-10002", "HR", "Head of HR", null, null),
        new(5, "System Admin", "admin@hb.co.za", "admin", "HB-00000", "IT", "System Administrator", null, null),
        new(6, "Pieter van der Berg", "pieter@hb.co.za", "teamMember", "HB-156902", "Finance", "Finance Analyst", 3, 1),
        new(7, "Ayanda Khumalo", "ayanda@hb.co.za", "teamMember", "HB-219033", "Operations", "Operations Manager", 3, 1),
        new(8, "Zanele Sithole", "zanele@hb.co.za", "teamMember", "HB-198741", "HR", "HR Generalist", 3, 1),
        new(9, "Bongani Cele", "bongani@hb.co.za", "teamMember", "HB-234512", "IT", "IT Systems Lead", 4, 1),
        new(10, "Fatima Ismail", "fatima@hb.co.za", "teamMember", "HB-167823", "Legal", "Legal Counsel", 3, 1),
        new(11, "Siphamandla Ndlovu", "siphamandla@hb.co.za", "teamMember", "HB-244001", "Marketing", "Brand Strategist", 4, 1),
        new(12, "James van Wyk", "james@npn.co.za", "approver", "NPN-10001", "Engineering", "Line Manager", null, 2),
        new(13, "Aisha Patel", "aisha@npn.co.za", "approver", "NPN-10002", "HR", "Head of HR", null, 2),
        new(14, "Kabelo Molefe", "kabelo@npn.co.za", "teamMember", "NPN-20001", "Engineering", "Software Engineer", 12, 2),
        new(15, "Nomsa Dlamini", "nomsa@npn.co.za", "teamMember", "NPN-20002", "Finance", "Financial Controller", 12, 2),
        new(16, "Ravi Sharma", "ravi@npn.co.za", "teamMember", "NPN-20003", "Marketing", "Marketing Manager", 12, 2),
        new(17, "Lebo Mokoena", "lebo@npn.co.za", "teamMember", "NPN-20004", "Legal", "Legal Advisor", 13, 2),
        new(18, "Sipho Ndlovu", "sipho.n@npn.co.za", "teamMember", "NPN-20005", "Operations", "Operations Lead", 12, 2),
        new(19, "Fatima Jacobs", "fatima.j@npn.co.za", "teamMember", "NPN-20006", "IT", "IT Manager", 13, 2),
        new(20, "Thabo Zulu", "thabo.z@npn.co.za", "teamMember", "NPN-20007", "Sales", "Sales Director", 12, 2),
        new(21, "Admin NPN", "admin@npn.co.za", "admin", "NPN-00000", "IT", "System Administrator", null, 2),
    ];

    public static readonly SeedDeclaration[] Declarations =
    [
        new("GHE-2024-0047", "Nomvula Dlamini", 1, "HB-204478", "Sipho Nkosi", "Senior Brand Manager", "Marketing", "Hollywoodbets Group", "Brand & Communications", "Hospitality", "Tsogo Sun Hotels", 8500, "2024-11-12", "Sipho Nkosi", 3, "Pending", "Corporate dinner for key partners at Sandton Sun", "Client \u2013 Strategic Partner", "Received", "Supplier", "John Smith", "No", null, "Relationship Maintenance", "2024-11-10", "2", "No", null, 1),
        new("GHE-2024-0046", "Thabo Mokoena", 2, "HB-187234", "Lindiwe Zulu", "Sales Executive", "Sales", "Hollywoodbets Group", "Enterprise Sales", "Gift", "Makro", 1200, "2024-11-10", "Lindiwe Zulu", 4, "Approved", "End-of-year gift basket received from supplier", "Supplier \u2013 Regular", "Received", "Supplier", "Jane Dube", "No", null, "Festive", "2024-11-08", "1", "No", null, 1),
        new("GHE-2024-0045", "Ayanda Khumalo", 7, "HB-219033", "Sipho Nkosi", "Operations Manager", "Operations", "Hollywoodbets Group", "Operations", "Entertainment", "Emirates Airline", 34000, "2024-11-08", "Sipho Nkosi", 3, "Pending", "Business class flights and lounge access for conference", "Counterparty \u2013 Technology", "Received", "Customer", "Ahmed Al-Rashid", "Yes", null, "Other", "2024-11-05", "3", "No", null, 1),
        new("GHE-2024-0044", "Pieter van der Berg", 6, "HB-156902", "Sipho Nkosi", "Finance Analyst", "Finance", "Hollywoodbets Group", "Financial Reporting", "Hospitality", "La Colombe Restaurant", 3200, "2024-11-06", "Sipho Nkosi", 3, "Pending", "Lunch meeting with audit consultants", "Service Provider \u2013 Annual", "Given", "Customer", "Mark Johnson", "No", null, "Relationship Maintenance", "2024-11-04", "1", "No", null, 1),
        new("GHE-2024-0043", "Zanele Sithole", 8, "HB-198741", "Sipho Nkosi", "HR Generalist", "HR", "Hollywoodbets Group", "People & Culture", "Gift", "Woolworths", 650, "2024-11-04", "Lindiwe Zulu", 4, "Approved", "Festive season hamper from staffing agency", "Supplier \u2013 Staffing", "Received", "Supplier", "Thandi Molefe", "No", null, "Festive", "2024-11-02", "1", "No", null, 1),
        new("GHE-2024-0042", "Bongani Cele", 9, "HB-234512", "Lindiwe Zulu", "IT Systems Lead", "IT", "Hollywoodbets Group", "Technology", "Entertainment", "Sun International", 12800, "2024-11-02", "Lindiwe Zulu", 4, "Pending", "Golf day and networking event hosted by Sun International", "Counterparty \u2013 IT Solutions", "Received", "Supplier", "Riaan Botha", "Yes", null, "Relationship Maintenance", "2024-10-31", "2", "No", null, 1),
        new("GHE-2024-0041", "Fatima Ismail", 10, "HB-167823", "Sipho Nkosi", "Legal Counsel", "Legal", "Hollywoodbets Group", "Legal & Compliance", "Gift", "Edgars", 890, "2024-10-30", "Lindiwe Zulu", 4, "Returned", "Clothing voucher received at legal conference", "External \u2013 Industry Event", "Received", "Customer", "Priya Naidoo", "N/A", null, "Other", "2024-10-28", "1", "No", null, 1),
        new("GHE-2024-0040", "Siphamandla Ndlovu", 11, "HB-244001", "Lindiwe Zulu", "Brand Strategist", "Marketing", "Hollywoodbets Group", "Brand & Communications", "Hospitality", "Radisson Blu", 5600, "2024-10-28", "Lindiwe Zulu", 4, "Draft", "Team dinner for campaign launch celebration", "Internal \u2013 Team Event", "Given", "Team Member", "Lebo Mahlangu", "No", null, "Milestone", "2024-10-25", "1", "No", null, 1),
        new("GHE-2025-0011", "Nomvula Dlamini", 1, "HB-204478", "Sipho Nkosi", "Senior Brand Manager", "Marketing", "Hollywoodbets Group", "Brand & Communications", "Gift", "Nike SA", 1500, "2025-06-15", "Lindiwe Zulu", 4, "Pending", "Promotional merchandise received at a brand activation event", "Supplier \u2013 Marketing", "Received", "Supplier", "Mike Brown", "No", null, "Business Meeting", "2025-06-14", "1", "No", null, 1),
        new("GHE-2025-0010", "Thabo Mokoena", 2, "HB-187234", "Lindiwe Zulu", "Sales Executive", "Sales", "Hollywoodbets Group", "Enterprise Sales", "Entertainment", "Vodacom SA", 4500, "2025-06-12", "Lindiwe Zulu", 4, "Pending", "Client dinner and tickets to Springbok match at Loftus Versfeld", "Client \u2013 Key Account", "Received", "Customer", "Thabo Mokoena", "No", null, "Relationship Maintenance", "2025-06-10", "2", "No", null, 1),
        new("GHE-2025-0009", "Nomvula Dlamini", 1, "HB-204478", "Sipho Nkosi", "Senior Brand Manager", "Marketing", "Hollywoodbets Group", "Brand & Communications", "Hospitality", "Southern Sun", 2200, "2025-06-08", "Lindiwe Zulu", 4, "Approved", "Overnight accommodation for conference attendance", "Supplier \u2013 Hospitality", "Received", "Supplier", "Nomsa Khumalo", "No", null, "Milestone", "2025-06-07", "1", "No", null, 1),
        new("GHE-2025-0008", "Ayanda Khumalo", 7, "HB-219033", "Sipho Nkosi", "Operations Manager", "Operations", "Hollywoodbets Group", "Operations", "Gift", "Deloitte SA", 800, "2025-06-05", "Lindiwe Zulu", 4, "Pending", "Corporate gift basket sent to audit team as appreciation", "Service Provider \u2013 Annual Audit", "Given", "Customer", "Sarah van Wyk", "No", null, "Festive Season", "2025-06-03", "1", "No", null, 1),
        new("GHE-2025-0007", "Pieter van der Berg", 6, "HB-156902", "Sipho Nkosi", "Finance Analyst", "Finance", "Hollywoodbets Group", "Financial Reporting", "Hospitality", "Standard Bank", 3800, "2025-06-01", "Sipho Nkosi", 3, "Pending", "Working lunch with banking partners to discuss credit facilities", "Banking Partner", "Given", "Customer", "Peter Mkhize", "Yes", null, "Business Meeting", "2025-05-30", "1", "No", null, 1),
        new("GHE-2025-0020", "Lindiwe Zulu", 4, "HB-10002", "Sipho Nkosi", "Head of HR", "HR", "Hollywoodbets Group", "People & Culture", "Hospitality", "The Campus Honeydew", 1800, "2025-06-18", "Sipho Nkosi", 3, "Pending", "HR leadership offsite venue booking", "Venue Provider", "Given", "Supplier", "Naledi Mokoena", "No", null, "Business Meeting", "2025-06-17", "1", "No", null, 1),
        new("GHE-2025-0021", "Lindiwe Zulu", 4, "HB-10002", "Sipho Nkosi", "Head of HR", "HR", "Hollywoodbets Group", "People & Culture", "Gift", "Clicks", 320, "2025-06-20", "Sipho Nkosi", 3, "Approved", "Wellness gift for long-serving employee", "Retailer", "Given", "Supplier", "Kgomotso Mokoena", "No", null, "Milestone", "2025-06-19", "1", "No", null, 1),
        new("GHE-NPN-0001", "Kabelo Molefe", 14, "NPN-20001", "James van Wyk", "Software Engineer", "Engineering", "Naspers Limited", "Platform Engineering", "Gift", "Microsoft SA", 750, "2025-06-10", "James van Wyk", 12, "Pending", "Developer conference swag bag", "Technology Partner", "Received", "Supplier", "Liam O'Brien", "No", null, "Business Meeting", "2025-06-09", "1", "No", null, 2),
        new("GHE-NPN-0002", "Nomsa Dlamini", 15, "NPN-20002", "James van Wyk", "Financial Controller", "Finance", "Naspers Limited", "Group Finance", "Hospitality", "KPMG", 4200, "2025-06-12", "James van Wyk", 12, "Pending", "Audit closing dinner at The Saxon Hotel", "Audit Partner", "Received", "Supplier", "David Nkosi", "Yes", null, "Milestone", "2025-06-11", "1", "No", null, 2),
        new("GHE-NPN-0003", "Ravi Sharma", 16, "NPN-20003", "James van Wyk", "Marketing Manager", "Marketing", "Naspers Limited", "Group Marketing", "Entertainment", "SuperSport", 12500, "2025-06-15", "Aisha Patel", 13, "Pending", "VIP box at Champions League final screening", "Media Partner", "Received", "Customer", "Mark Richards", "Yes", null, "Relationship Maintenance", "2025-06-14", "2", "No", null, 2),
        new("GHE-NPN-0004", "Lebo Mokoena", 17, "NPN-20004", "Aisha Patel", "Legal Advisor", "Legal", "Naspers Limited", "Group Legal", "Gift", "Webber Wentzel", 2200, "2025-06-18", "James van Wyk", 12, "Draft", "Law firm anniversary gift received at legal summit", "External \u2013 Industry Event", "Received", "Customer", "Adv. Mthethwa", "No", null, "Other", "2025-06-17", "1", "No", null, 2),
        new("GHE-NPN-0005", "Sipho Ndlovu", 18, "NPN-20005", "James van Wyk", "Operations Lead", "Operations", "Naspers Limited", "Group Operations", "Hospitality", "Gautrain", 650, "2025-06-20", "James van Wyk", 12, "Approved", "Executive transport service for board meeting", "Service Provider", "Received", "Supplier", "Busisiwe Mkhize", "No", null, "Business Meeting", "2025-06-19", "1", "No", null, 2),
    ];

    public static readonly SeedWorkflowRule[] WorkflowRules =
    [
        new(1, "Low Value (R0\u2013R1000)", "low", 1),
        new(2, "High Value (configured threshold)", "high", 2),
    ];

    public static readonly SeedWorkflowRuleStep[] WorkflowRuleSteps =
    [
        new(1, 1, "lineManager", "Line Manager Review"),
        new(2, 1, "lineManager", "Line Manager Review"),
        new(2, 2, "hr", "HR Review"),
    ];

    public static readonly SeedWorkflowInstance[] WorkflowInstances =
    [
        Instance("GHE-2024-0047", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2024-0045", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2024-0044", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2024-0042", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0011", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0010", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0008", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0007", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0009",
            Step(1, "lineManager", 3, "Sipho Nkosi", "approved", "accept", "Approved. Reasonable expense for conference attendance.", "2025-06-09T10:30:00.000Z"),
            Step(2, "hr", 4, "Lindiwe Zulu", "approved", "org", "Approved for organisation pool.", "2025-06-10T14:00:00.000Z")),
        Instance("GHE-2025-0020", PendingStep(1, "lineManager", 3, "Sipho Nkosi"), PendingStep(2, "hr", 4, "Lindiwe Zulu")),
        Instance("GHE-2025-0021",
            Step(1, "lineManager", 3, "Sipho Nkosi", "approved", "accept", "Approved by line manager.", "2025-06-20T09:00:00.000Z"),
            Step(2, "hr", 4, "Lindiwe Zulu", "approved", "org", "Approved for organisation pool.", "2025-06-20T11:30:00.000Z")),
        // Missing Approved/Returned instances (H6)
        Instance("GHE-2024-0046",
            Step(1, "lineManager", 4, "Lindiwe Zulu", "approved", "accept", "Approved.", "2024-11-11T10:00:00.000Z"),
            Step(2, "hr", 4, "Lindiwe Zulu", "approved", "org", "Approved for organisation pool.", "2024-11-11T14:00:00.000Z")),
        Instance("GHE-2024-0043",
            Step(1, "lineManager", 3, "Sipho Nkosi", "approved", "accept", "Approved.", "2024-11-05T09:00:00.000Z")),
        Instance("GHE-2024-0041",
            Step(1, "lineManager", 3, "Sipho Nkosi", "approved", "accept", "Approved by LM.", "2024-10-29T10:00:00.000Z"),
            Step(2, "hr", 4, "Lindiwe Zulu", "returned", "return", "Need more detail", "2024-10-30T10:00:00.000Z")),
        Instance("GHE-NPN-0001", PendingStep(1, "lineManager", 12, "James van Wyk")),
        Instance("GHE-NPN-0002", PendingStep(1, "lineManager", 12, "James van Wyk"), PendingStep(2, "hr", 13, "Aisha Patel")),
        Instance("GHE-NPN-0003", PendingStep(1, "lineManager", 12, "James van Wyk"), PendingStep(2, "hr", 13, "Aisha Patel")),
        Instance("GHE-NPN-0005",
            Step(1, "lineManager", 12, "James van Wyk", "approved", "accept", "Approved.", "2025-06-21T09:00:00.000Z")),
    ];

    public static readonly SeedApprovalOption[] ApprovalOptions =
    [
        new("opt-1", "return", "Return - Team member to provide additional information."),
        new("opt-2", "accept", "Approved - Team Member to accept the actual GHE or offered GHE in their personal capacity."),
        new("opt-3", "org", "Approved - Team Member to share the actual GHE or offered GHE with the Organisation Pool."),
        new("opt-4", "foundation", "Approved - Team Member to donate the actual GHE or offered GHE to the Hollywood Foundation."),
        new("opt-5", "decline", "Declined - Team Member to return the actual GHE or regret the offered GHE."),
    ];

    public const string DefaultEmailTemplate =
        "Hi {{ApproverName}},\n\nA new GHE Declaration ({{DeclarationID}}) from {{EmployeeName}} requires your review.\n\nPlease log into the system to approve or decline.\n\nRegards,\nCompliance Team";

    /// <summary>Serialized with System.Text.Json so escaping matches Node's
    /// JSON.stringify (newlines escaped, unicode kept literal).</summary>
    public static readonly string DefaultNotificationTemplates = System.Text.Json.JsonSerializer.Serialize(
        new Dictionary<string, object>
        {
            ["managerApproval"] = new
            {
                subject = "GHE Declaration \u2013 Approval Required - [Declaration ID]",
                body = "Hi [Approving Manager Name],\n\nA new Gift, Hospitality and Entertainment (GHE) declaration ([Declaration ID]) has been submitted by [Team Member Name] and requires your attention.\n\nPlease open the GHE Declaration App and review the declaration in your approval queue.\n\nKind regards,\nGHE Declaration System\n\nThis is an automated notification. Please do not reply to this email.",
            },
            ["hrApproval"] = new
            {
                subject = "GHE Declaration \u2013 HR Approval Required - [Declaration ID]",
                body = "Hi [HR Approver Name],\n\nGift, Hospitality and Entertainment (GHE) declaration [Declaration ID], submitted by [Team Member Name], requires HR approval.\n\nPlease open the GHE Declaration App and review the declaration in your approval queue.\n\nKind regards,\nGHE Declaration System\n\nThis is an automated notification. Please do not reply to this email.",
            },
            ["declarationReturned"] = new
            {
                subject = "GHE Declaration \u2013 Action Required - [Declaration ID]",
                body = "Hi [Team Member Name],\n\nYour Gift, Hospitality and Entertainment (GHE) declaration [Declaration ID] has been returned and requires your attention.\n\nPlease open the GHE Declaration App, find the declaration in My Declarations, review the feedback, make the required changes and resubmit it.\n\nKind regards,\nGHE Declaration System\n\nThis is an automated notification. Please do not reply to this email.",
            },
            ["declarationDeclined"] = new
            {
                subject = "GHE Declaration \u2013 Declined - [Declaration ID]",
                body = "Hi [Team Member Name],\n\nYour Gift, Hospitality and Entertainment (GHE) declaration [Declaration ID] has been reviewed and declined.\n\nPlease open the GHE Declaration App and find the declaration in My Declarations to view the outcome and any relevant feedback.\n\nKind regards,\nGHE Declaration System\n\nThis is an automated notification. Please do not reply to this email.",
            },
            ["declarationApproved"] = new
            {
                subject = "GHE Declaration \u2013 Approved - [Declaration ID]",
                body = "Hi [Team Member Name],\n\nYour Gift, Hospitality and Entertainment (GHE) declaration [Declaration ID] has completed the required approval process and has been [Manager Approval Option].\n\nPlease open the GHE Declaration App and find the declaration in My Declarations.\n\nKind regards,\nGHE Declaration System\n\nThis is an automated notification. Please do not reply to this email.",
            },
        });

    private static SeedWorkflowInstance Instance(string declarationId, params SeedStep[] steps) =>
        new(declarationId, steps);

    private static SeedStep PendingStep(int order, string role, long assignee, string assigneeName) =>
        Step(order, role, assignee, assigneeName, "pending", null, "", null);

    private static SeedStep Step(
        int order, string role, long assignee, string assigneeName,
        string status, string? decision, string notes, string? decidedAt) =>
        new(order, role, assignee, assigneeName, role == "hr" ? "HR Review" : "Line Manager Review",
            status, decision, notes, decidedAt, DecidedById: null, DecidedByName: null);
}
