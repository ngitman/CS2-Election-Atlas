import React from "react";
import { PanelSection, PanelSectionRow } from "cs2/ui";
import { DistrictView, PartyInfo } from "./bindings";
import { count } from "./format";
import { ResultRows } from "./ResultRows";

/** Props written by PrecinctElectionSection.OnWriteProperties in C#. */
interface PrecinctSectionProps {
  hasData: boolean;
  caption?: string;
  precinct?: DistrictView | null;
  parties?: PartyInfo[];
}

/**
 * The "Precinct" section in the game's own info panel while the map shows precincts: the precinct the selection is in,
 * with its result in the same rows as a district's Election section.
 */
export const PrecinctSection = (props: PrecinctSectionProps) => {
  const d = props.precinct;
  if (!props.hasData || !d) return null;
  const parties = props.parties ?? [];

  return (
    <PanelSection>
      <PanelSectionRow uppercase left="Precinct" right={d.name} />
      {props.caption ? <PanelSectionRow subRow left={props.caption} /> : null}
      {d.votes > 0 ? (
        <ResultRows d={d} parties={parties} />
      ) : (
        <PanelSectionRow left="No precinct result" right={`${count(d.eligible)} voters`} />
      )}
    </PanelSection>
  );
};
