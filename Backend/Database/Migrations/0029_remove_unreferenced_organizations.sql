-- Remove obsolete organization placeholders left by manual company mappings.
-- Organizations linked to users, declarations, workflow rules, counterparties,
-- or organization settings remain intact so history and configuration survive.
DELETE FROM "Organization" organization
WHERE NOT EXISTS (
        SELECT 1 FROM "User" user_row
        WHERE user_row."organizationId" = organization.id
    )
  AND NOT EXISTS (
        SELECT 1 FROM "Declaration" declaration_row
        WHERE declaration_row."organizationId" = organization.id
    )
  AND NOT EXISTS (
        SELECT 1 FROM "WorkflowRule" workflow_rule
        WHERE workflow_rule."organizationId" = organization.id
    )
  AND NOT EXISTS (
        SELECT 1 FROM "Counterparty" counterparty
        WHERE counterparty."organizationId" = organization.id
    )
  AND NOT EXISTS (
        SELECT 1 FROM "OrganizationSetting" organization_setting
        WHERE organization_setting."organizationId" = organization.id
    );
