-- Preserve the applied 0027 migration byte-for-byte. Its manager trigger
-- previously rejected managers that were inserted later in the same SQL
-- statement, before the self-referencing foreign key performs its deferred
-- statement-level existence check. The self-FK owns existence validation;
-- this trigger enforces only organization consistency when the manager row is
-- already visible.
CREATE OR REPLACE FUNCTION enforce_user_manager_organization() RETURNS trigger AS $$
DECLARE
  manager_organization bigint;
BEGIN
  IF NEW."managerId" IS NULL OR NEW."organizationId" IS NULL THEN
    RETURN NEW;
  END IF;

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
