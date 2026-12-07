import React from "react";
import { trigger, useValue } from "cs2/api";
import { Panel } from "cs2/ui";
import { Districts, ElectionDayReplay, GROUP, PartyInfo, PrecinctMap, precinctMap$ } from "./bindings";
import { count, pct } from "./format";
import { Dot, ElectionPicker, StackBar } from "./parts";
import { ReplayView } from "./ReplayView";

/** Districts / Precincts, shown only when the map has a precinct layer. */
const LayerSwitch = ({ pm }: { pm: PrecinctMap }) => (
  <div className="ea-layer-switch">
    <div className={pm.showing ? "ea-btn" : "ea-btn ea-btn--on"} onClick={() => trigger(GROUP, "setMapLayer", "districts")}>
      Districts
    </div>
    <div className={pm.showing ? "ea-btn ea-btn--on" : "ea-btn"} onClick={() => trigger(GROUP, "setMapLayer", "precincts")}>
      Precincts
    </div>
  </div>
);

/**
 * One results legend for any map layer: citywide shares, each party with the regions (districts or precincts) it won,
 * and what the tint means. The layer only changes the unit and the notes.
 */
const ResultLegend = ({ parties, unit, picker, title, notes }: {
  parties: PartyInfo[]; unit: "district" | "precinct"; picker?: React.ReactNode; title?: string | null; notes: (string | null)[];
}) => (
  <>
    {picker}
    {title ? <div className="ea-legend-title">{title}</div> : null}
    <StackBar parties={parties} shares={parties.map((p) => p.share ?? 0)} legend={false} />
    {parties.map((p) => (
      <div key={p.id} className="ea-legend-row">
        <Dot color={p.color} />
        <span className="ea-legend-row__name ea-ellipsis">{p.name}</span>
        <span className="ea-bold ea-legend-row__share">{pct(p.share ?? 0)}</span>
        <span className="ea-muted ea-small ea-legend-row__won">{`${count(p.won ?? 0)} ${p.won === 1 ? unit : `${unit}s`}`}</span>
      </div>
    ))}
    <div className="ea-tint">
      <div className="ea-tint__bar" />
      <div className="ea-axis">
        <span>close race</span>
        <span>safe seat</span>
      </div>
    </div>
    {notes.filter((n) => n).map((n) => (
      <div key={n!} className="ea-muted ea-small">{n}</div>
    ))}
  </>
);

/**
 * The panel collapsed for the map view: which election the map shows, what the colors mean, and the way back.
 * Closing it ends the map view (the colors go with it).
 */
export const MapLegend = ({ d, cityContext, replay, onResults }: {
  d: Districts | null; cityContext?: string | null; replay: ElectionDayReplay | null; onResults: () => void;
}) => {
  const pm = useValue(precinctMap$);
  const precincts = pm?.available && pm.showing;
  return (
    <Panel draggable header="Election map" initialPosition={{ x: 0.02, y: 0.2 }} onClose={() => trigger(GROUP, "closePanel")} style={{ width: "300rem" }}>
      <div className="ea-body">
        {cityContext ? <div className="ea-muted ea-small ea-ellipsis ea-city-context" title={cityContext}>{cityContext}</div> : null}
        {pm?.available ? <LayerSwitch pm={pm} /> : null}
        {replay ? (
          <>
            <ReplayView r={replay} map onResults={onResults} />
            {precincts ? (
              <div className="ea-muted ea-small">
                {replay.finished ? "Click a precinct for its result." : "Precincts report with their districts."}
              </div>
            ) : null}
          </>
        ) : (
          <>
            {precincts ? (
              <ResultLegend parties={pm!.parties} unit="precinct" title={pm!.title} picker={d?.count ? <ElectionPicker d={d} /> : null}
                notes={[pm!.note, "Current district lines are drawn over the precincts."]} />
            ) : d && d.count ? (
              <ResultLegend parties={d.parties ?? []} unit="district" picker={<ElectionPicker d={d} />}
                notes={["Grey districts have no result in this election. Click a district for its details."]} />
            ) : (
              <div className="ea-empty">No election to show yet.</div>
            )}
            <div className="ea-actions">
              <div className="ea-btn ea-btn--primary" onClick={() => trigger(GROUP, "hideMap")}>
                Back to results
              </div>
            </div>
          </>
        )}
      </div>
    </Panel>
  );
};
