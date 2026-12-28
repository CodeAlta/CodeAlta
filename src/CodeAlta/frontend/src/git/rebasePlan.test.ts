import assert from "node:assert/strict";
import test from "node:test";
import { keptCommits, meltsInto, messageLimit, moveRow, plannedMessage, planChanges, planProblem, planSteps, rebaseRows, withAction, withMessage, writesMessage, type RebaseRow } from "./rebasePlan";

const commits = ["d", "c", "b", "a"].map(id => ({ id, shortId: id, author: "Ada", time: null, message: `add ${id}`, published: false }));
const plan = (...actions: RebaseRow["action"][]) => actions.reduce<readonly RebaseRow[]>((rows, action, index) => action === "pick" ? rows : withAction(rows, index, action), rebaseRows(commits));

test("a plan is given to git from its oldest commit", () => {
  assert.deepEqual(planSteps(plan("drop", "fixup", "squash", "pick")).map(step => `${step.action} ${step.commit}`), ["pick a", "squash b", "fixup c", "drop d"]);
  assert.equal(keptCommits(plan("drop", "fixup", "squash", "pick")), 1);
});

test("a melted commit goes into the nearest older one that is kept", () => {
  const rows = plan("squash", "drop", "pick", "pick");
  assert.equal(meltsInto(rows, 0), 2);
  assert.equal(plannedMessage(rows, 2), "add b\n\nadd d");
  assert.equal(writesMessage(rows, 2), true);
  assert.equal(writesMessage(plan("fixup", "drop", "pick", "pick"), 2), false, "A fixup leaves the message as it is.");
  assert.equal(planProblem(plan("pick", "pick", "pick", "squash")), "The oldest commit that is kept has none below it to be joined to.");
  assert.equal(planProblem(plan("pick", "pick", "fixup", "drop")), "The oldest commit that is kept has none below it to be joined to.");
  assert.equal(planProblem(plan("drop", "drop", "drop", "drop")), "Every commit is dropped: reset the branch instead.");
});

test("only a message that was written is sent", () => {
  assert.deepEqual(planSteps(plan("pick", "reword", "pick", "pick")).map(step => step.message), [null, null, null, null]);
  const reworded = withMessage(plan("pick", "reword", "pick", "pick"), 1, " better c\n");
  assert.deepEqual(planSteps(reworded).map(step => step.message), [null, null, "better c", null]);
  assert.equal(planProblem(withMessage(reworded, 1, " ")), "A commit needs a message.");
  // One that is written, or put together from squashed ones, has to fit: nothing of it is cut.
  assert.equal(planProblem(withMessage(reworded, 1, "x".repeat(messageLimit))), null);
  assert.equal(planProblem(withMessage(reworded, 1, "x".repeat(messageLimit + 1))), "The message is too long: git takes 16,384 characters here.");
  const long = commits.map(item => ({ ...item, message: "y".repeat(messageLimit / 2) }));
  assert.equal(planProblem(withAction(rebaseRows(long), 2, "squash")), "The message is too long: git takes 16,384 characters here.");
  // The message goes with the action that asked for it.
  assert.deepEqual(planSteps(withAction(reworded, 1, "pick")).map(step => step.message), [null, null, null, null]);
});

test("a plan that changes nothing says so", () => {
  const rows = rebaseRows(commits);
  assert.equal(planChanges(rows, commits), false);
  assert.equal(planChanges(plan("pick", "reword", "pick", "pick"), commits), false);
  assert.equal(planChanges(moveRow(rows, 0, 1), commits), true);
  assert.equal(planChanges(moveRow(moveRow(rows, 0, 2), 2, 0), commits), false);
  assert.equal(planChanges(plan("drop", "pick", "pick", "pick"), commits), true);
  assert.equal(moveRow(rows, 0, 9), rows);
});
