export const CARD_TEXT = {
  unevaluable: "This rule cannot run as set, so it sends no alerts. Open the rule, check its settings, and save it.",
  partlyUnevaluable:
    "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set. Open the rule, check its settings, and save it.",
  repeatUnevaluable:
    "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only. Open the rule, check its settings, and save it.",
  noLevelZeroChannel:
    "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends. Open the rule and check its channels.",
  forecastOff:
    "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set. Open the rule to see which setting.",
  held: "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
  heldClosed:
    "This alert had no usable data for 24 hours, so Nocturne closes the alert. The rule cannot send alerts until usable data comes back.",
  relayDown:
    "Nocturne Relay is not delivering this server's alerts. Alerts go to the channels of this server that do not use the relay until it delivers again.",
  relayRestored: "Nocturne Relay is delivering this server's alerts again.",
  unrenderedKind: "Nocturne sent this notice, and this build does not render it. Open Nocturne to see it.",
};

/** The card's title for each relay notice kind. */
export const RELAY_TITLES = {
  relayDown: "Nocturne Relay down",
  relayRestored: "Nocturne Relay restored",
} as const;

/** Why the relay does not deliver, as one sentence; the wire name of the hold names the case. */
export const RELAY_HOLD_TEXT: Record<string, string> = {
  not_connected: "This server is not connected to Nocturne Relay.",
  key_refused: "Nocturne Relay does not accept the key of this server.",
  no_plan_token: "This server has no current Nocturne Relay plan.",
  plan_ended: "The Nocturne Relay plan of this server has ended.",
  not_reachable: "Nocturne Relay cannot be reached.",
  sends_failing: "The last 3 sends through Nocturne Relay failed.",
  transport_failing: "Nocturne Relay cannot reach this chat service.",
};

export function relayHoldText(hold: string | undefined): string {
  return (hold && Object.hasOwn(RELAY_HOLD_TEXT, hold) && RELAY_HOLD_TEXT[hold]) || "Nocturne Relay does not send alerts now.";
}
