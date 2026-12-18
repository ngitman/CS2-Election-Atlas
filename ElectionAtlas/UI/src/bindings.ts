import { bindValue } from "cs2/api";

// Must match ElectionsUISystem.kGroup in C#. Shapes below mirror Systems/UiWriters.cs.
export const GROUP = "electionAtlas";

export type GovernmentState = "NoCityHall" | "AwaitingFounding" | "Active" | "Suspended";

export interface PartyInfo {
  id: string;
  name: string;
  color: string;
  economic?: number;
  social?: number;
  share?: number;
  votes?: number;
  won?: number;
}

export interface EditorParty extends PartyInfo {
  economic: number;
  social: number;
}

export interface PartyEditorState {
  revision: number;
  message: string;
  minParties: number;
  maxParties: number;
  maxNameLength: number;
  parties: EditorParty[];
  twoPartyPreset: EditorParty[];
  fourPartyPreset: EditorParty[];
}

export interface ElectionSummary {
  number: number;
  month: number;
  rule: string;
  turnout: number;
  target: number;
  eligible: number;
  votes: number;
  governing: number;
  parties: PartyInfo[];
}

/** Points of approval each cause adds or takes away, citywide. */
export interface ApprovalTerms {
  unemployment: number;
  budget: number;
  tax: number;
  fees: number;
  buildings: number;
  coverage: number;
  rent: number;
  commute: number;
  homelessness: number;
}

export interface Overview {
  cityName?: string | null;
  loadedSaveName?: string | null;
  state: GovernmentState;
  today: number;
  cityHalls: number;
  efficiency: number;
  shutDown: boolean;
  switchedOff: boolean;
  shutdownMonths: number;
  nextElection: number;
  monthsUntil: number;
  elections: number;
  reading: boolean;
  devMonthOffset: number;
  /** Format of election data from a newer Election Atlas kept in this save; 0 when there's none. */
  newerSaveFormat: number;
  governing: PartyInfo | null;
  parties: PartyInfo[];
  /** The latest month's poll, or an interim one after a decision (never recorded). terms: null when the player switched them off. */
  poll: { month: number; approval: number; interim: boolean; terms: ApprovalTerms | null; intention: number[] } | null;
}

export interface DistrictView {
  id: number;
  index: number;
  version: number;
  /** False for the outside-any-district bucket: no seat, nothing on the map to select. */
  seat: boolean;
  name: string;
  /** "Urban core", "Suburban", ... or "" until the census has seen the district. */
  profile: string;
  eligible: number;
  votes: number;
  turnout: number;
  winner: number;
  winnerShare: number;
  margin: number;
  color: string;
  approval: number | null;
  partyVotes: number[];
  trend: (number | null)[];
}

export interface Districts extends Partial<ElectionSummary> {
  count: number;
  index?: number;
  approvalMonth?: number;
  districts?: DistrictView[];
}

export interface History {
  elections: (ElectionSummary & { index: number })[];
}

export interface Polls {
  parties: PartyInfo[];
  records: { month: number; approval: number; governing: string | null; intention: number[] }[];
}

export interface ElectionDayReplay {
  number: number;
  month: number;
  rule: string;
  voting: boolean;
  playing: boolean;
  finished: boolean;
  sample: boolean;
  live: boolean;
  beforePolls: boolean;
  hour: number;
  ballots: number;
  turnout: number;
  counted: number;
  districtsReported: number;
  districtCount: number;
  leader: number;
  /** The provisional leader changed hands with this report. */
  leadChanged: boolean;
  districts: { name: string; ballots: number; turnout: number }[];
  parties: PartyInfo[];
  wave: string[];
}

export interface ElectionNotice {
  id: number;
  results: boolean;
  cityName: string | null;
  governingParty: string | null;
}

/**
 * ElectionAtlas.PrecinctMap: whether the map has a precinct layer to switch to, and what it shows. Its parties
 * (ElectionAtlas.PrecinctMapParty) have the same fields the district legend uses: share citywide, precincts won.
 */
export interface PrecinctMap {
  available: boolean;
  showing: boolean;
  title: string | null;
  note: string | null;
  precincts: number;
  parties: PartyInfo[];
}

export const panelOpen$ = bindValue<boolean>(GROUP, "panelOpen", false);
export const citySession$ = bindValue<number>(GROUP, "citySession", 0);
export const governmentState$ = bindValue<GovernmentState>(GROUP, "governmentState", "NoCityHall");
// Raw bindings: C# writes these objects straight into the UI (no JSON strings to parse).
export const overview$ = bindValue<Overview | null>(GROUP, "overview", null);
export const districts$ = bindValue<Districts | null>(GROUP, "districts", null);
export const history$ = bindValue<History | null>(GROUP, "history", null);
export const polls$ = bindValue<Polls | null>(GROUP, "polls", null);
export const replay$ = bindValue<ElectionDayReplay | null>(GROUP, "replay", null);
export const electionNotice$ = bindValue<ElectionNotice | null>(GROUP, "electionNotice", null);
/** The newest election's Election Day is live (or its count is waiting to be seen): show the button beside Chirper. */
export const liveElection$ = bindValue<boolean>(GROUP, "liveElection", false);
export const partyEditor$ = bindValue<PartyEditorState | null>(GROUP, "partyEditor", null);
/** The panel is collapsed to the map legend and districts are colored by result. */
export const mapView$ = bindValue<boolean>(GROUP, "mapView", false);
/** The selected election's precinct layer, when precinct returns are available. */
export const precinctMap$ = bindValue<PrecinctMap | null>(GROUP, "precinctMap", null);

/** A party's share of a district's votes. The one place this is computed in the UI. */
export const partyShare = (d: DistrictView, party: number): number => (d.votes > 0 ? (d.partyVotes[party] ?? 0) / d.votes : 0);

/** Party indexes for a district, most votes first. Shared by the popup and the in-city section. */
export const byVotes = (d: DistrictView, partyCount: number): number[] =>
  Array.from({ length: partyCount }, (_, i) => i).sort((a, b) => (d.partyVotes[b] ?? 0) - (d.partyVotes[a] ?? 0));
