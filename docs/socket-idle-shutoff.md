# Smart-plug idle shutoff

Idle shutoff is an optional web setting on each writable, metered plug. It is
off by default. Saving it does not switch the plug. It applies only to the
specific installation-owned binding, never another channel or a device with a
matching cloud label. This is not a wallbox charging protocol or an electrical
safety feature; use rated equipment and the EVSE's native charge control for
EV charging.

SmartSolar needs two distinct, fresh ON samples above 10 W and then five
minutes of measured ON samples at or below 5 W. A sample above 5 W interrupts
the low-power interval. Samples cannot be more than 75 seconds apart or old.
Repeated copies of one measurement do not advance the timer. A long wait at
zero before a load starts, loss of a data source, contradictory or stale power,
and a service restart are not evidence of a finished load. SmartSolar starts
over after a reset.

The policy is suspended while a SmartSolar rule controls the plug. A new
manual or rule command resets the pending evidence. Before sending OFF,
SmartSolar revalidates the opt-in, binding, eligibility and command history and
rereads fresh low power. It uses the same durable command and receipt path as
other automations. It does not repeat an unsuccessful or ambiguous command in
that observed ON session. The usual unresolved-command rules still apply.

The integration must report a timestamp for the watt sample itself. A clock
showing when SmartSolar fetched the data, a connectivity timestamp, or an older
switch-state observation is not a substitute. The signed Aqara worker source
can furnish this timestamp only when its API confirms a watt resource for a
single channel. Other existing integrations that omit power timestamps cannot
cause a shutoff even when they can display watts. A fresh signed provider
release is required to deploy newly added provider telemetry support.
