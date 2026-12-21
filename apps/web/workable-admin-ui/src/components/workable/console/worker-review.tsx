"use client";

import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Textarea } from "@/components/ui/textarea";
import { formatDateTime, workableFetch, type WorkableConnection, type WorkWorkerOverviewWorker } from "@/lib/workable";

export type ReviewAction = "Approve" | "Reject" | "Resolve";

type Decision = {
  request: { id: string; details: string };
  decision: string;
  reviewer: { id?: string | null };
  reason?: string | null;
  projectionFailed?: boolean;
  retainUntil?: string | null;
  decidedAt: string;
};

export function WorkerReview({ worker, connection, busy, decide }: {
  worker: Pick<WorkWorkerOverviewWorker, "workerId" | "suspension" | "checkpointAt">;
  connection: WorkableConnection;
  busy: boolean;
  decide: (action: ReviewAction, reason: string) => Promise<void>;
}) {
  const [reason, setReason] = useState("");
  const [history, setHistory] = useState<Decision[]>();
  const [failed, setFailed] = useState(false);
  const request = worker.suspension;
  const actions: ReviewAction[] = request?.isApproval ? ["Approve", "Reject"] : ["Resolve"];

  async function loadHistory() {
    setHistory(undefined);
    setFailed(false);
    try {
      setHistory(await workableFetch<Decision[]>(connection, "workers/" + worker.workerId.value + "/approvals"));
    } catch {
      setFailed(true);
    }
  }

  return (
    <div className="col-span-full space-y-2 text-sm">
      {worker.checkpointAt && <p>Last checkpoint {formatDateTime(worker.checkpointAt)}</p>}
      {request && (
        <section className="space-y-3 rounded-lg border p-4">
          <h3 className="font-medium">{request.isApproval ? "Approval required" : "Response required"}</h3>
          <p className="whitespace-pre-wrap break-words">{request.details}</p>
          <p>Requested {formatDateTime(request.requestedAt)}</p>
          {request.expiresAt && <p>Expires {formatDateTime(request.expiresAt)}</p>}
          <Textarea aria-label="Decision reason or response" maxLength={4096} value={reason}
            placeholder="Enter a decision reason or response" onChange={event => setReason(event.target.value)} />
          <div className="flex gap-2">
            {actions.map(action => (
              <Button key={action} disabled={busy || !reason.trim()} onClick={() => decide(action, reason.trim())}>
                {action}
              </Button>
            ))}
          </div>
        </section>
      )}
      <Button variant="outline" size="sm" onClick={loadHistory}>View approval history</Button>
      {failed && <p role="alert">Unable to load approval history.</p>}
      {history?.length === 0 && <p>No visible decisions.</p>}
      {history?.map(row => (
        <article key={row.request.id} className="border-t py-2">
          <strong>{row.decision}</strong> · {row.reviewer.id} · {formatDateTime(row.decidedAt)}
          <p>{row.request.details}</p>
          {row.reason && <p>{row.reason}</p>}
          {row.projectionFailed && <p>Work details were omitted because redaction failed.</p>}
          {row.retainUntil && <p>History expires {formatDateTime(row.retainUntil)}</p>}
        </article>
      ))}
    </div>
  );
}
