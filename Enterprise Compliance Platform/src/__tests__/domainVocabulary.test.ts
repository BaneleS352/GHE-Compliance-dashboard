import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import {
  DECLARATION_STATUSES,
  DECLARATION_TYPES,
  USER_ROLES,
  WORKFLOW_STEP_STATUSES,
} from "@/types/declaration";

// Cross-language contract (docs/SINGLE-SOURCE-OF-TRUTH-AUDIT.md F4-F6/F12):
// the same JSON is asserted by the ASP.NET DomainVocabularyContractTests.
// Vitest runs from the frontend package directory.
const contract = JSON.parse(
  readFileSync(resolve(process.cwd(), "../contracts/domain-vocabulary.json"), "utf8"),
) as Record<string, string[]>;

describe("domain vocabulary contract", () => {
  it.each([
    ["declarationStatus", DECLARATION_STATUSES],
    ["declarationType", DECLARATION_TYPES],
    ["userRole", USER_ROLES],
    ["workflowStepStatus", WORKFLOW_STEP_STATUSES],
  ] as const)("%s matches contracts/domain-vocabulary.json", (property, values) => {
    expect([...values].sort()).toEqual([...contract[property]].sort());
  });
});
