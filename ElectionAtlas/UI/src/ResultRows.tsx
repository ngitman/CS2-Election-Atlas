import React from "react";
import { PanelSectionRow } from "cs2/ui";
import { DistrictView, PartyInfo, partyShare, byVotes } from "./bindings";
import { count, pct, points } from "./format";
import { Dot } from "./parts";

/**
 * A region's result as info-panel rows: each party by votes (the winner first, in bold with a tag), the margin and the
 * turnout. Districts and precincts show their results with the same rows.
 */
export const ResultRows = ({ d, parties }: { d: DistrictView; parties: PartyInfo[] }) => {
  const winner = d.winner >= 0 ? parties[d.winner] : undefined;
  return (
    <>
      {byVotes(d, parties.length).map((i) => {
        // The winner is first (most votes) and set apart by weight and a tag, not a separate "won" row.
        const won = d.votes > 0 && i === d.winner;
        return (
          <PanelSectionRow
            key={parties[i].id}
            subRow={!won}
            left={
              <div className={won ? "ea-party ea-bold" : "ea-party"}>
                <Dot color={parties[i].color} />
                {parties[i].name}
                {won ? <span className="ea-tag">Winner</span> : null}
              </div>
            }
            right={<span className={won ? "ea-bold" : ""}>{`${pct(partyShare(d, i))} · ${count(d.partyVotes[i])}`}</span>}
          />
        );
      })}
      {winner && d.votes > 0 ? <PanelSectionRow subRow left="Margin" right={points(d.margin)} /> : null}
      <PanelSectionRow left="Turnout" right={`${pct(d.turnout)} of ${count(d.eligible)}`} />
    </>
  );
};
