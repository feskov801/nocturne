import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { flushSync } from "svelte";
import PushoverChannelEditor from "./PushoverChannelEditor.svelte";
import { ChannelType, AlertRuleSeverity } from "@nocturne/api-client";
import type { ChannelDef } from "./types";
import { parsePushoverMetadata } from "./types";

function pushoverChannel(over: Partial<ChannelDef> = {}): ChannelDef {
  return {
    _uid: "u1",
    channelType: ChannelType.Pushover,
    destination: "userkey00000000000000000000001",
    destinationLabel: "",
    metadata: null,
    ...over,
  };
}

describe("PushoverChannelEditor", () => {
  it("hides the emergency bounds while the priority follows a non-critical severity", async () => {
    const channel = $state(pushoverChannel());
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByTestId("pushover-priority-trigger")).toBeVisible();
    expect(document.getElementById("pushover-retry-0")).toBeNull();
  });

  it("shows the emergency bounds when the priority follows a critical severity", async () => {
    const channel = $state(pushoverChannel());
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Critical });

    await expect.element(page.getByText(/Emergency repeats every/)).toBeVisible();
    await expect.element(page.getByTestId("pushover-retry")).toBeVisible();
    await expect.element(page.getByTestId("pushover-expire")).toBeVisible();
  });

  it("shows the emergency bounds for an explicit emergency priority on any severity", async () => {
    const channel = $state(pushoverChannel({ metadata: { priority: 2 } }));
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Warning });

    await expect.element(page.getByText(/Emergency repeats every/)).toBeVisible();
  });

  it("hides the emergency bounds when a critical rule pins a lower priority", async () => {
    const channel = $state(pushoverChannel({ metadata: { priority: 0 } }));
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Critical });

    await expect.element(page.getByTestId("pushover-priority-trigger")).toBeVisible();
    expect(document.getElementById("pushover-retry-0")).toBeNull();
  });

  it("offers the silent sounds only when the channel does not send at emergency priority", async () => {
    const channel = $state(pushoverChannel());
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Critical });

    const sounds = [...document.querySelectorAll("#pushover-sounds-0 option")].map(
      (option) => (option as HTMLOptionElement).value,
    );
    expect(sounds).toContain("siren");
    expect(sounds).not.toContain("vibrate");
    expect(sounds).not.toContain("none");
  });

  it("offers the silent sounds to a critical rule that pins a lower priority", async () => {
    const channel = $state(pushoverChannel({ metadata: { priority: 0 } }));
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Critical });

    const sounds = [...document.querySelectorAll("#pushover-sounds-0 option")].map(
      (option) => (option as HTMLOptionElement).value,
    );
    expect(sounds).toContain("vibrate");
    expect(sounds).toContain("none");
  });

  it("typing a device persists it into the metadata", async () => {
    const channel = $state(pushoverChannel());
    render(PushoverChannelEditor, { channel, index: 0, severity: AlertRuleSeverity.Warning });

    await page.getByTestId("pushover-device").fill("iphone");
    flushSync();

    expect(parsePushoverMetadata(channel.metadata)?.device).toBe("iphone");
  });
});
