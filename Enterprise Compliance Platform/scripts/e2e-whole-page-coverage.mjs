import fs from "node:fs";
import path from "node:path";
import ts from "typescript";

const root = process.cwd();
const e2eRoot = path.join(root, "e2e");
const specFiles = fs.readdirSync(e2eRoot)
  .filter((file) => file.endsWith(".spec.ts"))
  .sort()
  .map((file) => path.join(e2eRoot, file));
const analysisFiles = [...specFiles, path.join(e2eRoot, "common-helpers.ts")];

const actionMethods = new Set([
  "click", "fill", "selectOption", "setInputFiles", "press", "pressSequentially",
  "check", "uncheck", "hover", "focus", "goto", "reload", "dispatchEvent",
  "tap", "dblclick", "dragTo", "clear", "type",
]);
const wholePageChecks = new Set([
  "assertWholePage", "assertCurrentWholePage", "assertCurrentPage", "assertSignedOutPage",
]);
const purePageChecks = new Set([
  "assertWholePage", "assertCurrentWholePage", "assertCurrentPage", "assertSignedOutPage", "assertVisible", "assertPage",
]);
const pageContractHelpers = new Set([
  "login", "sidebar", "clickReviewFor", "clickEditResubmitFor", "pickDecision", "submitDecision",
  "verifyStatus", "open", "completeLowValueGift", "autoFilled", "receivedGiven", "select",
  "fill", "textarea", "substantiation", "date", "number", "submit", "closeModal",
  "openEmployeeSignIn", "signOut", "openGiftForm", "reopenDraft", "submitLowValueDeclaration",
  "createLowValueDeclaration", "createGiftDeclaration", "fillProtectionPassword",
  "downloadProtectedExport", "openFilteredAdminReport",
]);
const pageObjectInteractionMethods = new Set([
  "login", "sidebar", "search", "clickReviewFor", "clickEditResubmitFor", "pickDecision",
  "submitDecision", "verifyStatus", "assertVisible", "open", "completeLowValueGift",
  "autoFilled", "receivedGiven", "select", "fill", "textarea", "substantiation",
  "date", "number", "submit", "waitForDraftDescription", "closeModal",
]);
const helperInteractionFunctions = new Set([
  "login", "sidebar", "search", "clickReviewFor", "clickEditResubmitFor", "pickDecision",
  "submitDecision", "verifyStatus", "assertVisible", "open", "completeLowValueGift",
  "autoFilled", "receivedGiven", "select", "fill", "textarea", "substantiation",
  "date", "number", "submit", "waitForDraftDescription", "closeModal",
  "openEmployeeSignIn", "signOut", "openGiftForm", "reopenDraft", "submitLowValueDeclaration",
  "createLowValueDeclaration", "createGiftDeclaration",
  "fillProtectionPassword", "downloadProtectedExport", "openFilteredAdminReport",
]);

function callName(call) {
  if (ts.isIdentifier(call.expression)) return call.expression.text;
  if (ts.isPropertyAccessExpression(call.expression)) return call.expression.name.text;
  return "";
}

function collectCalls(node, sourceFile, calls = []) {
  if (ts.isCallExpression(node)) calls.push(node);
  ts.forEachChild(node, (child) => { collectCalls(child, sourceFile, calls); });
  return calls;
}

function collectDirectActions(node, sourceFile, actions = []) {
  if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression)) {
    const method = node.expression.name.text;
    const receiver = node.expression.expression.getText(sourceFile).replace(/\s+/g, "");
    const apiOrEvaluation = receiver.startsWith("page.request") || receiver === "page.evaluate";
    const wrappedPageObjectAction = ["this", "app", "decl", "declaration"].includes(receiver)
      && pageObjectInteractionMethods.has(method);
    if (actionMethods.has(method) && !apiOrEvaluation
      && !wrappedPageObjectAction
      && !["type", "clear", "focus", "hover"].includes(method)) actions.push(node);
  }
  ts.forEachChild(node, (child) => { collectDirectActions(child, sourceFile, actions); });
  return actions;
}

function isPageObjectInteraction(call, sourceFile) {
  if (!ts.isCallExpression(call)) return false;
  if (ts.isIdentifier(call.expression)) return helperInteractionFunctions.has(call.expression.text);
  if (!ts.isPropertyAccessExpression(call.expression)) return false;
  const receiver = call.expression.expression.getText(sourceFile).replace(/\s+/g, "");
  return ["app", "decl", "declaration"].includes(receiver)
    && helperInteractionFunctions.has(call.expression.name.text);
}

function auditActionBody(body, sourceFile, file, label, { navigationSequence = false, compoundSelection = false } = {}) {
  const actions = collectDirectActions(body, sourceFile)
    .sort((a, b) => a.getStart(sourceFile) - b.getStart(sourceFile));
  if (actions.length === 0) return;
  helperActionCount += actions.length;

  const checkAfter = (action, nextAction) => collectCalls(body, sourceFile).some((item) =>
    purePageChecks.has(callName(item))
    && item.getStart(sourceFile) > action.end
    && item.getStart(sourceFile) < (nextAction?.getStart(sourceFile) ?? body.end));

  if (navigationSequence) {
    if (!checkAfter(actions[actions.length - 1])) {
      violations.push(`${path.relative(root, file)} ${label} navigates without a final whole-page assertion`);
    }
    return;
  }

  if (compoundSelection) {
    if (!checkAfter(actions[actions.length - 1])) {
      violations.push(`${path.relative(root, file)} ${label} selects an option without a whole-page assertion afterward`);
    }
    return;
  }

  for (let index = 0; index < actions.length; index += 1) {
    const action = actions[index];
    if (!checkAfter(action, actions[index + 1])) {
      const line = sourceFile.getLineAndCharacterOfPosition(action.getStart(sourceFile)).line + 1;
      violations.push(`${path.relative(root, file)}:${line} ${label} has a browser interaction without a following whole-page assertion`);
    }
  }
}

function isTestDeclaration(call) {
  if (!ts.isPropertyAccessExpression(call.expression)) {
    return ts.isIdentifier(call.expression) && call.expression.text === "test";
  }
  return ts.isIdentifier(call.expression.expression)
    && call.expression.expression.text === "test"
    && ["test", "only"].includes(call.expression.name.text);
}

const violations = [];
let testCount = 0;
let actionCount = 0;
let helperActionCount = 0;

for (const file of analysisFiles) {
  const text = fs.readFileSync(file, "utf8");
  const sourceFile = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true, ts.ScriptKind.TS);
  function auditHelperFunctions(node) {
    if (ts.isFunctionDeclaration(node) && node.body && node.name) {
      const name = node.name.text;
      if (name !== "clickSidebar" && name !== "waitForSidebar" && name !== "pageState" && name !== "apiRequest" && name !== "sessionToken" && name !== "login") {
        auditActionBody(node.body, sourceFile, file, `helper ${name}`);
      }
    }
    if (ts.isMethodDeclaration(node) && node.body && helperInteractionFunctions.has(node.name.getText(sourceFile))) {
      const name = node.name.getText(sourceFile);
      auditActionBody(node.body, sourceFile, file, `page-object method ${name}`, {
        compoundSelection: name === "select" || name === "receivedGiven",
      });
    }
    if (ts.isFunctionDeclaration(node) && node.body && helperInteractionFunctions.has(node.name?.text ?? "") && node.name?.text !== "login") {
      const name = node.name.text;
      auditActionBody(node.body, sourceFile, file, `interaction helper ${name}`);
    }
    if (ts.isMethodDeclaration(node) && node.body && pageContractHelpers.has(node.name.getText(sourceFile))) {
      const calls = collectCalls(node.body, sourceFile);
      const actions = collectDirectActions(node.body, sourceFile);
      if (actions.length && !calls.some((item) => purePageChecks.has(callName(item)))) {
        violations.push(`${path.relative(root, file)} page-contract helper ${node.name.getText(sourceFile)} has browser actions but no whole-page assertion`);
      }
    }
    if (ts.isFunctionDeclaration(node) && node.body && pageContractHelpers.has(node.name?.text ?? "")) {
      const calls = collectCalls(node.body, sourceFile);
      const actions = collectDirectActions(node.body, sourceFile);
      if (actions.length && !calls.some((item) => purePageChecks.has(callName(item)))) {
        violations.push(`${path.relative(root, file)} page-contract helper ${node.name.text} has browser actions but no whole-page assertion`);
      }
    }
    ts.forEachChild(node, (child) => { auditHelperFunctions(child); });
  }
  auditHelperFunctions(sourceFile);

  if (!file.endsWith(".spec.ts")) continue;
  for (const call of collectCalls(sourceFile, sourceFile)) {
    if (!isTestDeclaration(call)) continue;
    const title = call.arguments[0];
    const callback = call.arguments.find((argument) => ts.isArrowFunction(argument) || ts.isFunctionExpression(argument));
    if (!callback || !title) continue;

    testCount += 1;
    const line = sourceFile.getLineAndCharacterOfPosition(call.getStart(sourceFile)).line + 1;
    if (!ts.isStringLiteral(title) && !ts.isNoSubstitutionTemplateLiteral(title)) {
      violations.push(`${path.relative(root, file)}:${line} uses a dynamic test title that the coverage gate cannot audit`);
    }
    const callbackCalls = collectCalls(callback.body, sourceFile);
    const actions = collectDirectActions(callback.body, sourceFile)
      .sort((a, b) => a.getStart(sourceFile) - b.getStart(sourceFile));
    const interactionHelpers = callbackCalls.filter((item) => isPageObjectInteraction(item, sourceFile));
    const interactionEvents = [...actions, ...interactionHelpers]
      .sort((a, b) => a.getStart(sourceFile) - b.getStart(sourceFile));
    const firstInteractiveAction = interactionEvents.find((item) =>
      !actions.includes(item)
      || !ts.isPropertyAccessExpression(item.expression)
      || !["goto", "reload"].includes(item.expression.name.text));
    const initialContract = callbackCalls.some((item) =>
      (wholePageChecks.has(callName(item)) || pageContractHelpers.has(callName(item)))
      && (!firstInteractiveAction || item.getStart(sourceFile) <= firstInteractiveAction.getStart(sourceFile)));
    if (!initialContract) {
      violations.push(`${path.relative(root, file)}:${line} ${title.text ?? "test"} has no whole-page contract`);
    }

    actionCount += actions.length;
    for (let index = 0; index < interactionEvents.length; index += 1) {
      const event = interactionEvents[index];
      if (!actions.includes(event)) continue;
      const nextEvent = interactionEvents[index + 1];
      const nextCheck = callbackCalls.find((item) =>
        purePageChecks.has(callName(item))
        && item.getStart(sourceFile) > event.end
        && item.getStart(sourceFile) < (nextEvent?.getStart(sourceFile) ?? callback.body.end));
      if (!nextCheck) {
        const actionLine = sourceFile.getLineAndCharacterOfPosition(event.getStart(sourceFile)).line + 1;
        const nextLabel = nextEvent ? `${callName(nextEvent)}@${sourceFile.getLineAndCharacterOfPosition(nextEvent.getStart(sourceFile)).line + 1}` : "end";
        const checks = callbackCalls.filter((item) => purePageChecks.has(callName(item))).map((item) => `${callName(item)}@${sourceFile.getLineAndCharacterOfPosition(item.getStart(sourceFile)).line + 1}`).join(",");
        violations.push(`${path.relative(root, file)}:${actionLine} ${title.text ?? "test"} has a direct interaction without a whole-page check before next=${nextLabel}; checks=${checks}`);
      }
    }
  }
}

if (testCount === 0) violations.push("No Playwright test declarations were found in e2e/*.spec.ts");

if (violations.length > 0) {
  console.error("Whole-page E2E coverage gate failed:");
  for (const violation of violations) console.error(`- ${violation}`);
  process.exit(1);
}

console.log(`Whole-page E2E coverage gate passed: ${testCount} tests, ${actionCount} test interactions, and ${helperActionCount} helper interactions checked.`);
