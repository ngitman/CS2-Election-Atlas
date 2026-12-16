import React from "react";
import { Overview } from "./bindings";
import { approvalPct, monthLabel, months } from "./format";
import { Dot } from "./parts";

/** One glance: who governs, how the city feels, when it votes next. Plus a callout when something's wrong. */
export const GovernmentStrip = ({ o }: { o: Overview | null }) => {
  if (!o || !o.state) return null;

  // One string per callout: Cohtml lays out sibling text nodes as separate boxes, which broke these lines in game.
  // Before the founding election nobody governs, so a shutdown costs no party anything; say that instead.
  const shutdownText = !o.governing
    ? "Government shutdown: the City Hall isn't working. No party governs yet, so nobody is penalised for it."
    : `Government shutdown: the City Hall isn't working${o.shutdownMonths > 0 ? ` (${months(o.shutdownMonths)} this term)` : ""}. ` +
      "The governing party loses approval every month, and votes at the next election.";

  const callout =
    o.state === "NoCityHall" ? (
      <div className="ea-callout ea-callout--info">Build a City Hall to start holding elections.</div>
    ) : o.state === "Suspended" ? (
      <div className="ea-callout">The City Hall is gone, so elections are suspended. Rebuild it to resume; past results are kept.</div>
    ) : o.shutDown ? (
      <div className="ea-callout">{shutdownText}</div>
    ) : o.shutdownMonths > 0 && o.governing ? (
      <div className="ea-callout">{`The City Hall was shut down for ${months(o.shutdownMonths)} this term. Voters will remember at the next election.`}</div>
    ) : null;

  const next =
    o.monthsUntil < 0 ? "Not scheduled" : o.monthsUntil === 0 ? "Due now" : monthLabel(o.nextElection);
  const nextCaption = o.reading ? "Counting votes…" : o.monthsUntil > 0 ? `in ${months(o.monthsUntil)}` : o.state === "AwaitingFounding" ? "founding election" : "";

  return (
    <div>
      {callout}
      <div className="ea-strip">
        <div className="ea-strip__cell">
          <div className="ea-muted ea-small">Governing</div>
          <div className="ea-strip__value ea-party">
            {o.governing ? <Dot color={o.governing.color} large /> : null}
            {o.governing ? o.governing.name : "Nobody yet"}
          </div>
        </div>
        <div className="ea-strip__cell">
          <div className="ea-muted ea-small">Approval</div>
          <div className="ea-strip__value">{o.poll ? approvalPct(o.poll.approval) : "-"}</div>
          <div className="ea-muted ea-small">{!o.poll ? "no poll yet" : o.poll.interim ? "after recent decisions" : `poll of ${monthLabel(o.poll.month)}`}</div>
        </div>
        <div className="ea-strip__cell">
          <div className="ea-muted ea-small">Next election</div>
          <div className="ea-strip__value">{next}</div>
          <div className="ea-muted ea-small">{nextCaption}</div>
        </div>
      </div>
    </div>
  );
};
