<script lang="ts">
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { AlertRuleSeverity } from "@nocturne/api-client";
  import type { ChannelDef, PushoverMetadata } from "./types";
  import { parsePushoverMetadata } from "./types";

  interface Props {
    /** The single pushover channel being edited. */
    channel: ChannelDef;
    /** Index used to scope element ids within the channel list. */
    index: number;
    /** The rule's severity, so "by the rule's severity" is treated as what the send uses it for. */
    severity?: AlertRuleSeverity;
  }

  let { channel = $bindable(), index, severity = AlertRuleSeverity.Warning }: Props = $props();

  /** The server defaults an emergency send carries when the editor leaves the fields blank. */
  const DEFAULT_RETRY = 60;
  const DEFAULT_EXPIRE = 1800;
  const RETRY_MIN = 30;
  const EXPIRE_MAX = 10800;

  /** The built-in sound names Pushover's message API answers with. Blank keeps the user's tone. */
  const SOUND_NAMES = [
    "pushover",
    "bike",
    "bugle",
    "cashregister",
    "classical",
    "cosmic",
    "falling",
    "gamelan",
    "incoming",
    "intermission",
    "magic",
    "mechanical",
    "pianobar",
    "siren",
    "spacealarm",
    "tugboat",
    "alien",
    "climb",
    "persistent",
    "echo",
    "updown",
    "vibrate",
    "none",
  ];

  /** Pushover does not allow these two sounds at emergency priority. */
  const DISALLOWED_EMERGENCY_SOUNDS = new Set(["vibrate", "none"]);
  const SOUND_NAME_PATTERN = /^[A-Za-z0-9_-]{1,64}$/;

  const meta = $derived(parsePushoverMetadata(channel.metadata) ?? {});
  // An emergency send is an explicit priority 2, or the channel left the priority to the rule's
  // severity and that severity is critical — the send raises the effective priority to 2 either
  // way, so the editor's sounds and bounds must follow both.
  const isEmergency = $derived(
    meta.priority === 2 || (meta.priority === undefined && severity === AlertRuleSeverity.Critical)
  );
  const soundOptions = $derived(
    isEmergency
      ? SOUND_NAMES.filter((sound) => !DISALLOWED_EMERGENCY_SOUNDS.has(sound))
      : SOUND_NAMES
  );
  const isDisallowedEmergencySound = $derived(
    isEmergency &&
      meta.sound !== undefined &&
      DISALLOWED_EMERGENCY_SOUNDS.has(meta.sound.toLowerCase())
  );
  const isInvalidSoundName = $derived(
    meta.sound !== undefined && !SOUND_NAME_PATTERN.test(meta.sound)
  );

  const PRIORITY_LABELS: Record<string, string> = {
    "-2": "Quiet (-2): no notification",
    "-1": "Low (-1): no sound",
    "0": "Normal (0)",
    "1": "High (1): bypasses quiet hours",
    "2": "Emergency (2): repeats until acknowledged",
  };

  function update(patch: Partial<PushoverMetadata>): void {
    const merged = { ...meta, ...patch };
    const cleaned: PushoverMetadata = {};
    if (merged.device) cleaned.device = merged.device;
    if (typeof merged.priority === "number") cleaned.priority = merged.priority;
    if (merged.sound) cleaned.sound = merged.sound;
    if (typeof merged.retry === "number") cleaned.retry = merged.retry;
    if (typeof merged.expire === "number") cleaned.expire = merged.expire;
    channel.metadata = Object.keys(cleaned).length > 0 ? cleaned : null;
  }

  function setPriority(value: string): void {
    update({ priority: value === "auto" ? undefined : Number(value) });
  }

  function setSound(value: string): void {
    update({ sound: value === "" ? undefined : value });
  }

  function setDevice(value: string): void {
    update({ device: value.trim() === "" ? undefined : value.trim() });
  }

  function setRetry(value: string): void {
    update({ retry: value.trim() === "" ? undefined : Number(value) });
  }

  function setExpire(value: string): void {
    update({ expire: value.trim() === "" ? undefined : Number(value) });
  }
</script>

<div class="space-y-3">
  <div class="space-y-1.5">
    <Label size="sm" for="pushover-device-{index}">Device (optional)</Label>
    <Input
      id="pushover-device-{index}"
      type="text"
      size="sm"
      data-testid="pushover-device"
      placeholder="All devices"
      value={meta.device ?? ""}
      oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
        setDevice(e.currentTarget.value);
      }}
    />
    <p class="text-xs text-muted-foreground">
      One device name, or several comma-separated, to notify instead of every device on the account.
    </p>
  </div>

  <div class="space-y-1.5">
    <Label size="sm" for="pushover-priority-{index}">Priority</Label>
    <Select.Root
      type="single"
      value={meta.priority === undefined ? "auto" : String(meta.priority)}
      onValueChange={(v) => setPriority(v)}
    >
      <Select.Trigger
        id="pushover-priority-{index}"
        size="sm"
        class="w-56"
        data-testid="pushover-priority-trigger"
      >
        {meta.priority === undefined
          ? "By the rule's severity"
          : (PRIORITY_LABELS[String(meta.priority)] ?? String(meta.priority))}
      </Select.Trigger>
      <Select.Content>
        <Select.Item value="auto" label="By the rule's severity" />
        <Select.Item value="-2" label="Quiet (-2): no notification" />
        <Select.Item value="-1" label="Low (-1): no sound" />
        <Select.Item value="0" label="Normal (0)" />
        <Select.Item value="1" label="High (1): bypasses quiet hours" />
        <Select.Item value="2" label="Emergency (2): repeats until acknowledged" />
      </Select.Content>
    </Select.Root>
    <p class="text-xs text-muted-foreground">
      By severity, a critical rule sends emergency priority, a warning high, everything else normal.
    </p>
  </div>

  {#if isEmergency}
    <div
      class="flex items-start gap-2 rounded-md border border-status-warning/40 bg-status-warning/10 p-2 text-xs text-status-warning"
    >
      <TriangleAlert class="mt-0.5 h-3.5 w-3.5 shrink-0" />
      <span>
        Emergency repeats every {meta.retry ?? DEFAULT_RETRY} seconds for up to
        {Math.round((meta.expire ?? DEFAULT_EXPIRE) / 60)} minutes, until acknowledged in Pushover or
        the excursion resolves. Acknowledging in Pushover or Nocturne cancels further repeats; a Pushover
        acknowledgement also acknowledges this alert in Nocturne, while the excursion itself stays open
        until glucose recovers.
      </span>
    </div>
    <div class="grid grid-cols-2 gap-2">
      <div class="space-y-1.5">
        <Label size="sm" for="pushover-retry-{index}">Retry (seconds)</Label>
        <Input
          id="pushover-retry-{index}"
          type="number"
          size="sm"
          data-testid="pushover-retry"
          min={RETRY_MIN}
          placeholder={String(DEFAULT_RETRY)}
          value={meta.retry ?? ""}
          oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
            setRetry(e.currentTarget.value);
          }}
        />
      </div>
      <div class="space-y-1.5">
        <Label size="sm" for="pushover-expire-{index}">Expire (seconds)</Label>
        <Input
          id="pushover-expire-{index}"
          type="number"
          size="sm"
          data-testid="pushover-expire"
          min={1}
          max={EXPIRE_MAX}
          placeholder={String(DEFAULT_EXPIRE)}
          value={meta.expire ?? ""}
          oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
            setExpire(e.currentTarget.value);
          }}
        />
      </div>
    </div>
    <p class="text-xs text-muted-foreground">
      Retry must be at least 30 seconds; expire may be up to 10,800 seconds (3 hours).
    </p>
  {/if}

  <div class="space-y-1.5">
    <Label size="sm" for="pushover-sound-{index}">Sound (optional)</Label>
    <Input
      id="pushover-sound-{index}"
      type="text"
      size="sm"
      list="pushover-sounds-{index}"
      placeholder="Default tone"
      aria-invalid={isDisallowedEmergencySound || isInvalidSoundName}
      aria-describedby="pushover-sound-help-{index}"
      value={meta.sound ?? ""}
      oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
        setSound(e.currentTarget.value.trim());
      }}
    />
    <datalist id="pushover-sounds-{index}">
      {#each soundOptions as sound (sound)}
        <option value={sound}></option>
      {/each}
    </datalist>
    <p id="pushover-sound-help-{index}" class="text-xs text-muted-foreground">
      Leave blank for your default tone. A custom sound uploaded to the account that owns the
      application — including one marked as an Apple critical alert — is sent by its name (up to 64
      letters, digits, underscores or hyphens). When you save the channel, Nocturne checks the name
      against Pushover's sound list, including custom sounds uploaded to the account that owns the
      application; an unknown name, or Pushover being unavailable for the check, stops the channel
      from saving.
    </p>
    <p class="text-xs {isEmergency ? 'text-status-warning' : 'text-muted-foreground'}">
      Emergency priority cannot use the vibrate or none sounds; Nocturne rejects them on save or
      send. Choose another sound or leave this field blank.
    </p>
    {#if isInvalidSoundName}
      <p class="text-xs text-status-warning">
        A sound name may contain only letters, digits, underscores and hyphens, up to 64 characters.
      </p>
    {/if}
  </div>
</div>
