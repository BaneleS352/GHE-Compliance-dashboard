import fs from "node:fs";
import path from "node:path";
import ts from "typescript";

const root = process.cwd();
const e2eRoot = path.join(root, "e2e");
function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const file = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(file) : [file];
  });
}
const e2eFiles = walk(e2eRoot).filter((file) => /\.(?:[cm]?[jt]sx?)$/i.test(file));
const specFiles = e2eFiles.filter((file) => /\.(?:spec|test)\.(?:[cm]?[jt]sx?)$/i.test(file)).sort();
const specFileSet = new Set(specFiles);
const analysisFiles = e2eFiles.sort();

const actionMethods = new Set([
  "click", "fill", "selectOption", "setInputFiles", "press", "pressSequentially",
  "check", "setChecked", "uncheck", "hover", "focus", "blur", "goto", "reload",
  "goBack", "goForward", "setContent", "setViewportSize", "dispatchEvent",
  "tap", "dblclick", "dragTo", "dragAndDrop", "clear", "type", "selectText",
  "move", "wheel", "down", "up", "insertText", "scrollIntoViewIfNeeded", "evaluate",
]);
const wholePageChecks = new Set([
  "assertWholePage", "assertCurrentWholePage", "assertCurrentPage", "assertSignedOutPage",
]);
// These low-level UI actions are intentionally checked by their composite
// page-object method, which installs the destination contract before asserting.
const delegatedActionHelpers = new Set(["clickSidebar"]);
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

function evaluationPerformsMutation(call, sourceFile) {
  if (!ts.isCallExpression(call) || callName(call) !== "evaluate") return false;
  const callback = call.arguments[0];
  // An opaque callback cannot be proven read-only, so require its caller to
  // recheck the page just as for a callback with a visible mutation.
  if (!callback || (!ts.isArrowFunction(callback) && !ts.isFunctionExpression(callback))) return true;

  const mutatingBrowserMethods = new Set([
    "setItem", "removeItem", "clear", "click", "focus", "blur", "select", "reset", "submit",
    "requestSubmit", "setAttribute", "removeAttribute", "toggleAttribute", "append",
    "prepend", "appendChild", "insertAdjacentHTML", "insertAdjacentElement",
    "replaceChildren", "replaceWith", "replaceChild", "remove", "dispatchEvent",
    "scrollIntoView", "scrollTo", "scrollBy", "setRangeText", "setSelectionRange",
    "reload", "assign", "replace", "pushState", "replaceState",
  ]);
  if (collectCalls(callback, sourceFile).some((candidate) =>
    ts.isPropertyAccessExpression(candidate.expression)
      && mutatingBrowserMethods.has(candidate.expression.name.text))) return true;

  const assignmentOperators = new Set([
    ts.SyntaxKind.EqualsToken, ts.SyntaxKind.PlusEqualsToken, ts.SyntaxKind.MinusEqualsToken,
    ts.SyntaxKind.AsteriskEqualsToken, ts.SyntaxKind.AsteriskAsteriskEqualsToken,
    ts.SyntaxKind.SlashEqualsToken, ts.SyntaxKind.PercentEqualsToken, ts.SyntaxKind.AmpersandEqualsToken,
    ts.SyntaxKind.BarEqualsToken, ts.SyntaxKind.CaretEqualsToken, ts.SyntaxKind.LessThanLessThanEqualsToken,
    ts.SyntaxKind.GreaterThanGreaterThanEqualsToken, ts.SyntaxKind.GreaterThanGreaterThanGreaterThanEqualsToken,
  ]);
  let propertyAssignment = false;
  const findPropertyAssignments = (node) => {
    if (ts.isBinaryExpression(node) && assignmentOperators.has(node.operatorToken.kind)
      && ts.isPropertyAccessExpression(node.left)) propertyAssignment = true;
    if (ts.isPrefixUnaryExpression(node) || ts.isPostfixUnaryExpression(node)) {
      if ((node.operator === ts.SyntaxKind.PlusPlusToken || node.operator === ts.SyntaxKind.MinusMinusToken)
        && ts.isPropertyAccessExpression(node.operand)) propertyAssignment = true;
    }
    ts.forEachChild(node, findPropertyAssignments);
  };
  findPropertyAssignments(callback.body);
  if (propertyAssignment) return true;

  return collectCalls(callback, sourceFile).some((candidate) => {
    if (!ts.isCallExpression(candidate) || !ts.isIdentifier(candidate.expression)
      || candidate.expression.text !== "fetch") return false;
    const init = candidate.arguments[1];
    if (!init) return false; // fetch defaults to GET
    if (!ts.isObjectLiteralExpression(init)) return true;
    if (init.properties.some((property) => ts.isSpreadAssignment(property))) return true;
    const method = init.properties.find((property) => {
      if (!ts.isPropertyAssignment(property)) return false;
      const name = property.name;
      return (ts.isIdentifier(name) || ts.isStringLiteral(name)) && name.text === "method";
    });
    if (!method) return init.properties.some((property) =>
      ts.isPropertyAssignment(property)
      && (ts.isIdentifier(property.name) || ts.isStringLiteral(property.name))
      && property.name.text === "body");
    if (!ts.isPropertyAssignment(method)) return true;
    return !ts.isStringLiteral(method.initializer)
      || !/^(GET|HEAD)$/i.test(method.initializer.text);
  });
}

function collectDirectActions(node, sourceFile, actions = []) {
  if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression)) {
    const method = node.expression.name.text;
    const receiver = node.expression.expression.getText(sourceFile).replace(/\s+/g, "");
    const isMutatingEvaluation = method === "evaluate" && evaluationPerformsMutation(node, sourceFile);
    const apiOrEvaluation = receiver.startsWith("page.request") || (method === "evaluate" && !isMutatingEvaluation);
    const wrappedPageObjectAction = ["this", "app", "decl", "declaration"].includes(receiver)
      && pageObjectInteractionMethods.has(method);
    if (actionMethods.has(method) && !apiOrEvaluation && !wrappedPageObjectAction) actions.push(node);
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
  const actions = [
    ...collectDirectActions(body, sourceFile),
    ...collectCalls(body, sourceFile).filter((call) => delegatedActionHelpers.has(callName(call))),
  ]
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

function testBindings(sourceFile) {
  const identifiers = new Set(["test"]);
  const namespaces = new Set();
  for (const statement of sourceFile.statements) {
    if (!ts.isImportDeclaration(statement)
      || !ts.isStringLiteral(statement.moduleSpecifier)
      || statement.moduleSpecifier.text !== "@playwright/test"
      || !statement.importClause?.namedBindings) continue;
    const bindings = statement.importClause.namedBindings;
    if (ts.isNamespaceImport(bindings)) namespaces.add(bindings.name.text);
    if (ts.isNamedImports(bindings)) {
      for (const element of bindings.elements) {
        if ((element.propertyName?.text ?? element.name.text) === "test") identifiers.add(element.name.text);
      }
    }
  }
  return { identifiers, namespaces };
}

function isTestDeclaration(call, bindings) {
  const expression = call.expression;
  if (ts.isIdentifier(expression)) return bindings.identifiers.has(expression.text);
  if (!ts.isPropertyAccessExpression(expression)) return false;
  if (bindings.identifiers.has(expression.expression.getText())
    && ["test", "only"].includes(expression.name.text)) return true;
  if (expression.name.text === "test" && ts.isIdentifier(expression.expression)
    && bindings.namespaces.has(expression.expression.text)) return true;
  return expression.name.text === "only"
    && ts.isPropertyAccessExpression(expression.expression)
    && expression.expression.name.text === "test"
    && ts.isIdentifier(expression.expression.expression)
    && bindings.namespaces.has(expression.expression.expression.text);
}

const violations = [];
let testCount = 0;
let actionCount = 0;
let helperActionCount = 0;

for (const file of analysisFiles) {
  const text = fs.readFileSync(file, "utf8");
  const extension = path.extname(file).toLowerCase();
  const scriptKind = extension === ".tsx" ? ts.ScriptKind.TSX
    : extension === ".jsx" ? ts.ScriptKind.JSX
      : [".js", ".mjs", ".cjs"].includes(extension) ? ts.ScriptKind.JS
        : ts.ScriptKind.TS;
  const sourceFile = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true, scriptKind);
  const bindings = testBindings(sourceFile);
  function auditHelperFunctions(node) {
    if (ts.isFunctionDeclaration(node) && node.body && node.name) {
      const name = node.name.text;
      if (name !== "clickSidebar" && name !== "waitForSidebar" && name !== "pageState" && name !== "apiRequest" && name !== "sessionToken") {
        auditActionBody(node.body, sourceFile, file, `${helperInteractionFunctions.has(name) ? "interaction helper" : "helper"} ${name}`, {
          navigationSequence: name === "login",
        });
      }
    }
    if (ts.isMethodDeclaration(node) && node.body) {
      const name = node.name.getText(sourceFile);
      const calls = collectCalls(node.body, sourceFile);
      const hasDirectActions = collectDirectActions(node.body, sourceFile).length > 0;
      const hasDelegatedActions = calls.some((item) => delegatedActionHelpers.has(callName(item)));
      if (hasDirectActions || hasDelegatedActions) {
        auditActionBody(node.body, sourceFile, file, `browser method ${name}`, {
          compoundSelection: name === "select" || name === "receivedGiven",
        });
      }
    }
    if (ts.isMethodDeclaration(node) && node.body && pageContractHelpers.has(node.name.getText(sourceFile))) {
      const calls = collectCalls(node.body, sourceFile);
      const actions = collectDirectActions(node.body, sourceFile);
      const hasInteraction = actions.length > 0 || calls.some((item) =>
        delegatedActionHelpers.has(callName(item)));
      if (hasInteraction && !calls.some((item) => purePageChecks.has(callName(item)))) {
        violations.push(`${path.relative(root, file)} page-contract helper ${node.name.getText(sourceFile)} has browser actions but no whole-page assertion`);
      }
    }
    if (ts.isFunctionDeclaration(node) && node.body && pageContractHelpers.has(node.name?.text ?? "")) {
      const calls = collectCalls(node.body, sourceFile);
      const actions = collectDirectActions(node.body, sourceFile);
      const hasInteraction = actions.length > 0 || calls.some((item) =>
        delegatedActionHelpers.has(callName(item)));
      if (hasInteraction && !calls.some((item) => purePageChecks.has(callName(item)))) {
        violations.push(`${path.relative(root, file)} page-contract helper ${node.name.text} has browser actions but no whole-page assertion`);
      }
    }
    ts.forEachChild(node, (child) => { auditHelperFunctions(child); });
  }
  auditHelperFunctions(sourceFile);

  if (!specFileSet.has(file)) continue;
  for (const call of collectCalls(sourceFile, sourceFile)) {
    if (!isTestDeclaration(call, bindings)) continue;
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

if (testCount === 0) violations.push("No Playwright test declarations were found under e2e/");

if (violations.length > 0) {
  console.error("Whole-page E2E coverage gate failed:");
  for (const violation of violations) console.error(`- ${violation}`);
  process.exit(1);
}

console.log(`Whole-page E2E coverage gate passed: ${testCount} tests, ${actionCount} test interactions, and ${helperActionCount} helper interactions checked.`);
