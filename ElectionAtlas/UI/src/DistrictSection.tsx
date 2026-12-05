import React from "react";
import { PanelSection, PanelSectionRow } from "cs2/ui";
import { DistrictView, ElectionSummary } from "./bindings";
import { approvalPct, monthLabel } from "./format";
import { ResultRows } from "./ResultRows";

/** Props written by DistrictElectionSection.OnWriteProperties in C# (shapes shared with the panel). */
interface DistrictSectionProps {
  hasData: boolean;
  governing?: string;
  governingColor?: string;
  district?: DistrictView;
  election?: ElectionSummary | null;
}

/**
 * The "Election" section in the game's own info panel when a district is selected in the city.
 * Uses the game's PanelSection / PanelSectionRow (the same components as its other info sections).
 */
export const DistrictSection = (props: DistrictSectionProps) => {
  const d = props.district;
  if (!props.hasData || !d) return null;
  const e = props.election;
  const parties = e?.parties ?? [];

  return (
    <PanelSection>
      <PanelSectionRow uppercase left="Election" right={e ? monthLabel(e.month) : "No election yet"} />
      {d.profile ? <PanelSectionRow left="Profile" right={d.profile} /> : null}
      {e ? <ResultRows d={d} parties={parties} /> : null}
      <PanelSectionRow
        left={props.governing ? `Approval of ${props.governing}` : "Approval"}
        right={d.approval !== null ? approvalPct(d.approval) : "not polled yet"}
      />
    </PanelSection>
  );
};
