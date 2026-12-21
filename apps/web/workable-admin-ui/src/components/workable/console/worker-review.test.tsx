import assert from "node:assert/strict";
import test from "node:test";
import { renderDom } from "@/test/dom";
import { WorkerReview } from "./worker-review";

const connection = { apiUrl: "https://console.example.com/workable", systemName: "Ops" };
const workerId = { value: "worker-1" };
const requestedAt = "2026-05-01T00:00:00Z";

for (const isApproval of [true, false]) {
  test("Require a reason and send only the allowed response for approval=" + isApproval, async () => {
    const decisions: string[] = [];
    const suspension = { id: "request", isApproval, requestedAt, details: "Check row 3",
      expiresAt: isApproval ? "2026-06-01T00:00:00Z" : null };
    const result = await renderDom(
      <WorkerReview worker={{ workerId, suspension, checkpointAt: requestedAt }} connection={connection}
        busy={false} decide={async (action, reason) => { decisions.push(action + " " + reason); }} />
    );
    try {
      const action = isApproval ? "Approve" : "Resolve";
      const button = result.getByRole("button", { name: action });
      assert.equal(button.hasAttribute("disabled"), true);
      assert.equal(result.container.textContent?.includes("Reject"), isApproval);
      await result.input(result.getByLabelText("Decision reason or response") as HTMLTextAreaElement, "  verified  ");
      await result.click(button);
      assert.deepEqual(decisions, [action + " verified"]);
    } finally {
      await result.restore();
    }
  });
}

test("Load and refresh visible approval decisions and surface errors", async () => {
  const original = globalThis.fetch;
  let attempts = 0;
  globalThis.fetch = async input => {
    assert.match(String(input), /workers\/worker-1\/approvals$/);
    if (++attempts === 1 || attempts === 4) throw new Error("offline");
    return Response.json(attempts === 2 ? [] : [{ request: { id: "req", details: "Review" },
      decision: "Approve", reviewer: { id: "checker" }, reason: "Checked", decidedAt: requestedAt },
      { request: { id: "redacted", details: "[omitted]" }, decision: "Reject", reviewer: { id: "reviewer" },
        projectionFailed: true, reason: null, decidedAt: requestedAt, retainUntil: "2026-05-02T00:00:00Z" }]);
  };
  const result = await renderDom(<WorkerReview connection={connection} worker={{ workerId }} busy decide={async () => {}} />);
  try {
    const button = result.getByRole("button", { name: "View approval history" });
    await result.click(button);
    await result.waitFor(() => result.getByRole("alert"));
    await result.click(button);
    await result.waitFor(() => result.getByText("No visible decisions."));
    await result.click(button);
    await result.waitFor(() => result.getByText("Checked"));
    assert.ok(result.getByText("Work details were omitted because redaction failed."));
    assert.ok(result.container.textContent?.includes("History expires"));
    await result.click(button);
    await result.waitFor(() => result.getByRole("alert"));
    assert.equal(result.container.textContent?.includes("Checked"), false);
  } finally {
    globalThis.fetch = original;
    await result.restore();
  }
});
