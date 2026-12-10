-- Organization relationship integrity (backend architecture audit, Phase 1).
--
-- Enforced here:
--   1. A user's department belongs to the user's organization.
--   2. A global (NULL-organization) user cannot link an organization-scoped
--      department.
--   3. A user's manager shares the user's organization when both are scoped;
--      a NULL organization on either side remains allowed.
--
-- Deliberately not enforced (documented service invariants):
--   - Declaration.organizationId versus declarer organization: admins may
--     create declarations for another organization on behalf of a declarer.
--   - Declaration versus counterparty organization: global (NULL) and
--     exact-organization counterparties are both valid.
--   - Team/department/organization pairing: the retired baseline had no such
--     invariant; a rule needs an owner decision first.

-- Supporting unique keys for composite references.
ALTER TABLE "Department"
  ADD CONSTRAINT "Department_id_organizationId_key" UNIQUE (id, "organizationId");
ALTER TABLE "User"
  ADD CONSTRAINT "User_id_organizationId_key" UNIQUE (id, "organizationId");

-- MATCH SIMPLE: a NULL organizationId is not checked by this foreign key, so
-- global users keep their existing semantics. The single-column department FK
-- keeps ON DELETE SET NULL; this composite reference is NO ACTION and is
-- satisfied once that action nulls departmentId.
ALTER TABLE "User"
  ADD CONSTRAINT "User_departmentId_organizationId_fkey"
  FOREIGN KEY ("departmentId", "organizationId")
  REFERENCES "Department" (id, "organizationId");

ALTER TABLE "User"
  ADD CONSTRAINT "User_global_department_check"
  CHECK ("organizationId" IS NOT NULL OR "departmentId" IS NULL);

-- A composite foreign key cannot express "manager organization is NULL or
-- equal", so the manager rule is a trigger. It runs for direct SQL writers
-- (fixtures, imports) as well as the API services.
CREATE OR REPLACE FUNCTION enforce_user_manager_organization() RETURNS trigger AS $$
DECLARE
  manager_organization bigint;
BEGIN
  IF NEW."managerId" IS NULL OR NEW."organizationId" IS NULL THEN
    RETURN NEW;
  END IF;

  -- Existence is the self-FK's responsibility (checked at statement end, so
  -- multi-row inserts may reference a manager inserted later in the same
  -- statement). This trigger only enforces organization consistency and sees
  -- a manager row when it already exists in the statement or table.
  SELECT "organizationId" INTO manager_organization
  FROM "User" WHERE id = NEW."managerId";
  IF FOUND AND manager_organization IS NOT NULL
     AND manager_organization <> NEW."organizationId" THEN
    RAISE EXCEPTION 'manager organization must match the user organization'
      USING ERRCODE = '23514', CONSTRAINT = 'User_manager_organization_check';
  END IF;

  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER "User_manager_organization_check"
BEFORE INSERT OR UPDATE OF "managerId", "organizationId" ON "User"
FOR EACH ROW EXECUTE FUNCTION enforce_user_manager_organization();
