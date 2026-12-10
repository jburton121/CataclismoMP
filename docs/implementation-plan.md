# Cataclismo co-op implementation plan

The release target is two players in built-in Skirmish and seeded Endless through a private Steam invite. Each player has a local camera, selection, control groups, and build preview. They share a faction, economy, and army. The host runs the clock and simulation, saves the match, and sends a fresh snapshot when the guest reconnects. Campaign comes later.

## How we test

- **You run the in-game tests.** You choose when to start, operate both clients or coordinate a second player, and report what you see. A test report can be as short as the map, which window had focus, the action, and what happened on each screen.
- **Codex prepares the build and monitors the run.** Codex compiles and installs the plugin when the games are closed, then follows both BepInEx logs during your test. If Steam drops the session, Codex cross-checks the Steam connection logs. Codex records the build, map, action, result, and log references in [the investigation notes](investigation.md), then prepares the smallest fix and a focused retest.
- **A playable milestone needs a manual pass.** The pass conditions below combine what you see with what the logs prove. Build checks and native analysis can happen between tests. Use disposable Skirmish slots and keep existing saves available.

## Host focus and Bowman regression test

1. Launch both clients with the updated plugin and join a fresh private Skirmish. Wait for **Shared Skirmish ready**. The guest should show **Host running**.
2. Alt-Tab from the running host to the guest. After several seconds, right-click walkable ground with one shared Bowman selected. Expect the Bowman to move while the host stays in the background. The host log should show `focused=False` and the guest log should show the accepted order and motion.
3. After the Bowman reaches the destination, click open ground to deselect it. Click the Bowman at its new position and give it a second move. Repeat once after the host gives that Bowman a move. Each click on the Bowman should reopen its unit card and each order should be accepted.
4. If movement stalls, report the label you see and approximately when it happened. **Host paused** indicates a clock pause. **Host connection lost** indicates the guest lost its co-op connection. The stock **Game Paused** banner refers to the guest’s local simulation. Codex will check the corresponding logs before changing either system.

## First-wave observation

1. Start a fresh private Skirmish from a disposable stock slot and wait for **Shared Skirmish ready** on the guest. Gameplay tracing is enabled for both local clients.
2. On the host, play from before the first wave until it ends. Note when the wave starts and ends. If the host never takes damage or kills an enemy, note that so we can distinguish an untested combat path from a zero counter.
3. Report any guest-side enemy spawn, damage, or unexpected resource change. The current guest can show the starting bowmen, supported bricks, and shared resources. Full enemy and combat replication comes after this observation.
4. Codex will match the role-tagged samples over the same interval. A useful run shows host wave progress and advancing host ticks. The guest clock should stay fixed. Compare guest registrations, removals, targeting calls, damage, and native economy operations with the host. Count incoming host stockpile updates separately. Investigate any guest gameplay changes before adding wave replication.

Forgotten Glade reached host defeat during wave one. Guest clock, spawn, damage, and removal counters confirmed the observed wave stayed on the host. The host reached 420 wood while the guest was stuck at 225. The new build sends absolute stockpile snapshots and presents host units and structures on the guest. A later test should clear a wave and verify the normal completion transition. [Wave evidence](investigation.md#full-wave-observation)

## First-wave replication retest

1. Join a new Skirmish on both updated clients. Place a standard sawmill on the host. Check that it appears on the guest and that each wood increase matches on both screens, including after passing 225 wood.
2. Recruit or move a player unit other than a Bowman on the host. Check that it appears and moves on the guest. Select that unit on the guest and give it a regular move order. If your map has a starting non-Bowman, use it for the move check before recruiting.
3. Start wave one. Check that the guest sees enemies appear and move, health change on attacked entities, and destroyed units or structures disappear. Check that the guest sees the host’s result if the Citadel falls. The host continues to run combat.
4. Codex will compare host and guest logs for the sawmill ID, applied wood totals, non-Bowman IDs, enemy registrations and removals, and the outcome. Watch for failed native spawns and any guest-side damage. Attack animations and projectile effects are separate runtime checks.

The Forgotten Glade retest verified the sawmill, wood matching at `499.17`, and guest movement orders for Iris and the close-range reinforcement. All 50 host enemies spawned on the guest. The guest removed only 14 of the 41 enemies removed by the host and missed the host’s defeat. The next implementation step is to trace removal and result delivery and reconcile the guest against the host’s surviving entities. [Retest evidence](investigation.md#first-wave-replication-implementation)

## Guest freeze retest

Run wave one on both clients with the updated build. If the guest scene freezes, note whether the camera still responds and whether **Waiting for host updates** appears. Codex will compare the host’s state sequence and pending removals with the guest’s received sequence and the result acknowledgment. The pass condition is that removals catch up and the final result appears on the guest, including after a temporary gap in updates.

In the protocol 5 retest, all 12 enemy deaths and four structure removals were confirmed, and guest state updates continued after host defeat. The guest still missed the result. The next development check is to trace the host's native defeat path to the result message. A longer wave remains necessary to retest the original freeze at its previous load. [Retest evidence](investigation.md#guest-freeze-during-wave-one)

## Walking and attack animation retest

Move one player unit on the host or guest. Verify that it walks or runs and returns to idle on the guest. Start the first wave and look for the horrors' gait and the attack motions on both sides. Tell Codex if an actor slides, holds a fixed pose, or repeats the wrong clip. The log identifies the unit type and clip the guest applied. Projectile and particle effects are separate checks. [Animation evidence](investigation.md#guest-unit-animations)

The player confirmed that the animations appeared on the guest. The host cleared the first wave. Missing arrows, spell effects, and death visuals led to the protocol 7 test below. [Retest evidence](investigation.md#guest-combat-effects)

### Protocol 8 timing retest

Restart both clients on protocol 8 and use a fresh stock Skirmish. Move a Bowman until it settles into idle. Then watch it fire repeatedly and watch a melee horror attack during the first wave. Compare the guest wind-up, release, and recovery against the host. Check that an arrow leaves during the firing pose and that the death animation hands off to a temporary, bloodied corpse when blood effects are enabled. Codex compares matching per-unit `animation start`, `animation stop`, and `animation correction` records and checks that guest damage stays at zero. [Timing evidence](investigation.md#guest-animation-timing)

## Guest combat effects retest

1. Join a fresh stock Skirmish on both protocol 7 clients. On the host, put a Bowman into combat. On the guest, watch for the arrow leaving the bow and reaching the target. Confirm that a killed horror plays a death clip, leaves a body that disappears, and immediately stops being selectable.
2. After that passes, check a melee hit, a burst or area projectile, Iris's impact, shield and summon, a special enemy death, and a collapsing building. Isolate guest audio for the sound check. Return to the menu after the run and check that lingering effects clear.
3. Codex compares `Co-op host effect launch`, `Co-op guest effect launch`, impact or miss IDs, and guest death lines. An effect log confirms a cue was handled. The player checks the screen and audio. Guest positive damage counts should remain zero. [Effect evidence](investigation.md#guest-combat-effects)

The first protocol 7 wave cleared with matching logs for 17 Bowman arrow launches and impacts, 97 particle cues, and 50 horror death visuals. The guest damage count stayed at zero. The visual pass and dedicated ability checks remain open. [Wave evidence](investigation.md#guest-combat-effects)

The player saw pale, hunched bodies on the guest where the host showed bloodied corpses and red pools. For the follow-up, compare a killed horror on both screens from the death animation through the fade. Confirm that the guest holds the final pose and grows a stock blood pool. With guest blood effects disabled, the body should still appear and fade. Check the guest log for `bodyBlocks`, `puddle`, `bloodied`, `hold`, and `fade`. [Corpse evidence](investigation.md#bloodied-corpse-retest)

## Implementation milestones

| Step | Implementation | Manual pass condition |
| --- | --- | --- |
| 1. Loader and build guard | Load one BepInEx 6 IL2CPP plugin for build `26567702`. Check the native DLL hash and required wrapper signatures. Log the fingerprint and maintain the native symbol and RVA notes. | Start a stock Skirmish with co-op inactive and confirm ordinary play. |
| 2. Vanilla baseline | Trace level readiness, clock resume, entity registration, committed construction, resource changes, and move dispatch. Record a valid placement, an invalid placement, and entity IDs after save and reload. | Confirm that a normal brick costs three stone and the saved archer and brick retain their recorded IDs on reload. |
| 3. Local move | Resolve the target from the host registry on Unity’s main thread. Check that the unit is alive, belongs to the player, and can be moved. Pass a one-unit list to the native move executor. | Move the requested archer while another unit stays selected. Reject dead, hostile, and missing IDs. |
| 4. Local build | Use the native placement checks for a single snapped Stone Brick. Isolate and restore preview objects and economy subscriptions. Defer guest placement while the host drags a build brush. | Preserve the host preview, charge once for a valid brick, and make no charge for rejected or repeated orders. |
| 5. Steam invite | Use a private two-seat lobby, the existing Steam callback pump, and a reliable handshake tied to the lobby peer and game fingerprint. | Join with a private invite on separate Steam accounts. Verify a compatible build and a rejected mismatched build. |
| 6. Shared map and clock | Use the stock Skirmish loading flow on both clients and compare terrain fingerprints. Keep the guest simulation passive and the host running when its window loses focus. Show the host’s clock state on the guest. | Switch from host to guest while the clock runs and verify a guest move. Observe guest simulation through a complete host wave. The manual pause and resume check is deferred. |
| 7. Entity replication | Map host IDs to guest replicas. Send an initial snapshot, reliable lifecycle events, and timestamped motion. Keep guest presentation and selection responsive while applying host updates. | See the same archer and brick on both clients. Destroy an entity and verify that its replica disappears and can no longer be selected. |
| 8. First live co-op slice | Capture normal guest controls, queue and validate orders on the host, and return a receipt for each request. Apply movement and brick placement through the native adapters. | Move one Bowman and place one plain Stone Brick in the same live match. Confirm independent selections and matching stone totals. |
| 9. Full Skirmish | Add construction, unit orders, combat, and match UI in separate groups. Replicate shared stockpiles, fog, objectives, waves, and results. Check competing purchases and simultaneous orders against the host. | Start and finish a stock Skirmish together. Compare both screens and repeat on the other built-in maps. |
| 10. Save and reconnect | Keep the host match running on guest disconnect. Use a fresh connection ID to load and reconcile the returning guest's world. Save continuation uses the stock host save controller and IDs from the restored world. | Rejoin during a wave, then continue a host save containing units and structures. |
| 11. Seeded Endless | Transfer the seed, biome, and generation options. Compare terrain, resources, and spawners before allowing orders. Reuse the command and reconnect paths and add Endless progression. | Load matching worlds, survive several waves, reconnect, and continue a saved match. |
| 12. Package and release | Package the plugin and setup instructions for the supported build after clean-install verification. Keep runtime evidence with the build and preserve ordinary single-player launches. | Test two Windows PCs, including invites, build rejection, delayed and duplicate orders, conflicting purchases, save continuation, and reconnects. |

The first live co-op slice passed in Charon’s Fork on one PC with two Steam accounts. After the guest collider update, the player confirmed movement works from both windows in Forgotten Glade. The logs show five guest orders accepted while the sandboxed host had no focus. Manual host pause and resume remains an open check. [Runtime evidence](investigation.md#runtime-checks)

### Step 9 standard guest construction

The player deferred the corpse health-bar retest and moved on to construction. The guest submits standard single placements by type, snapped position, and rotation. The host checks its stock build catalog and current restrictions, then calls the native construction planner with placement and cost checks enabled. The existing reliable order, stockpile, and entity messages carry the result. [Construction evidence](investigation.md#standard-guest-construction)

For the player-run check, place a rotated asymmetric piece and a second available piece beyond the brick and sawmill on a fresh stock Skirmish. Keep a different host build preview open during one placement. Compare the position, orientation, and resource totals on both screens. Attempt to place on the occupied tile again and confirm no extra piece or charge. Codex will check accepted and rejected order IDs, logged rotations, matching structure IDs, and stockpile updates when the player runs the test.

The rotated sawmill matched on both clients. The host charged 75 oxygen once. Spawning the guest replica briefly deducted another 75 oxygen before the next host stockpile update corrected it. Trace and prevent the replica's local charge before closing the shared-cost check. [Runtime evidence](investigation.md#standard-guest-construction)

Protocol 9 adds host construction progress and completion. The player-run check is to place a sawmill from the guest, watch the progress and finished appearance on both clients, and confirm that oxygen reflects one host charge. Compare the host and guest `Built` entries for the same structure ID and look for any temporary extra deduction. [Completion evidence](investigation.md#guest-construction-completion)

Protocol 35 adds guest construction particles and stock worker visuals. Build a sawmill near trees with a clear route to the Citadel. Compare the construction effect until completion, then watch for workers chopping, carrying logs to storage, and returning. Check one quarry delivery and compare both stockpiles across a delivery. Confirm that worker visuals clear when their building is removed or the match ends. [Construction and worker evidence](investigation.md#guest-construction-effects-and-workers)

Protocol 36 lets the guest add and remove workers using a built gatherer's stock controls. Test a sawmill and quarry with the panel open on both clients. Compare the count, limit, shared capacity, and visible workers after each click. Repeat at the limit and with insufficient capacity. Verify that a host-side assignment also updates the guest panel and that destroying a staffed building refunds capacity once. [Worker assignment evidence](investigation.md#guest-worker-assignment)

The player deferred the sawmill completion retest. Guest drag building now submits the ordered positions and rotations from the stock brush as individual build requests. The host checks and charges for each piece, pauses the queue during its own active brush, and sends the accepted structures through normal replication. For the drag-building check, drag a short row of bricks from the guest, then drag a row through one occupied tile. Compare the pieces and stone totals on both screens. Repeat while the host is holding a brush and confirm the guest orders resume after release. [Brush evidence](investigation.md#guest-drag-building)

The player-run guest brick row passed. All six bricks matched across clients, and the shared stone total decreased from 150 to 132 with one charge per brick. The occupied-tile and concurrent-brush checks remain open. [Runtime evidence](investigation.md#guest-drag-building)

### Step 9 guest blueprints

The guest positions and rotates a blueprint in the stock preview. At placement, the stock blueprint iterator resolves each piece and the mod submits its type, snapped position, and rotation. The host uses its normal per-piece placement and cost checks. Blueprint placement supports ordinary pieces and sends up to 32 unacknowledged orders at a time. Pieces that require upgrades or reinforcement inventory need their own authoritative purchase paths. [Blueprint evidence](investigation.md#guest-blueprint-placement)

For the player-run check, place a short rotated blueprint with more than one piece type from the guest. Compare the piece IDs, positions, rotations, construction progress, and shared stockpile. Repeat with a blocked tile and verify the host reports which placements it accepted and charges only for those pieces.

The player moved blueprint verification to the next test phase.

### Step 9 guest repairs

The guest's global repair button requests the stock Repair All action on the host. The host checks that a repair can start, then Cataclismo selects eligible damaged player structures, applies the normal costs, and restores health over time. Protocol 10 sends the host's health and repair state to the guest. [Repair evidence](investigation.md#guest-structure-repair)

In the next test phase, damage a structure and use the global repair button from the guest. Check that both clients show the same health recovery and the same shared resource charge. Try an unaffordable repair and a second click while repairs are active. Keep the rotated blueprint check in the same test phase.

### Step 9 guest rebuilding

The player deferred the blueprint and repair retests. Protocol 11 mirrors the host's surviving rebuild records into the guest's stock rebuild preview. The guest sends the selected area, and the host picks the eligible records and runs Cataclismo's native rebuild coroutine. Host stockpile and construction updates carry the outcome. [Rebuild evidence](investigation.md#guest-structure-rebuilding)

In the next test phase, lose part of a wall and select the area with the guest's rebuild tool. Compare the preview, replacement positions and rotations, construction progress, and shared resource charge. Confirm successful rebuilds lose their preview markers. Check a blocked or unaffordable replacement and confirm its marker remains available while the native record is valid.

### Step 9 guest enemy attacks and collapse

The guest keeps enemy replicas passive and displays the host's attack poses and effects. Only the host's health and removal updates can change established replicas. A guest support teardown cannot remove a neighboring brick before that brick's host removal arrives. [Combat and collapse evidence](investigation.md#guest-enemy-attacks-and-structure-collapse)

The first-wave logs from Forgotten Glade match all 50 enemy IDs, six brick removals, and 23 health updates through post-wave recovery. The guest blocked six local stress transitions and handled each affected brick as a separate host removal. The player's visual comparison of enemy facing and swings still determines whether they line up with each hit. An explicit Repair All or rebuild and menu exit remain open. Recycling follows this check in the construction plan.

Protocol 12 sends the host's enemy position and facing on confirmed structure hits and displays damage and collapse on the same clock. In the quarry retest, all 27 contacts matched with a maximum guest root-position error of 0.003 tiles. The player's screenshots showed the bodies at different locations. The guest horror visual correction disables the stock visual smoothing on verified replicas. Use the guest's stock and corrected modes during the quarry fight, and compare actual body renderer positions as well as both windows. [Visual investigation and live comparison](investigation.md#separate-guest-horror-visual-transforms)

The player-run quarry comparison caught a stock body-renderer gap of 9.256 tiles during the approach. After enabling the correction, all 25 visible attacks from eight horrors matched host body positions to within about 0.03 tiles. The guest bodies followed their roots after the quarry collapsed. Wave-spawned horrors and allied presentation are still open checks. [Quarry comparison](investigation.md#separate-guest-horror-visual-transforms)

### Step 9 guest recycling

Protocol 13 routes the stock Recycle tool to the host using shared structure IDs. The host checks the target and runs the normal cancellation or dismantle path. The guest displays deprecation and dismantle progress, and the host's stockpile and removal messages carry the refund and deletion. [Recycling investigation](investigation.md#guest-structure-recycling)

For the player-run check, use the guest's Recycle tool on a freestanding built stone brick, then cancel an unfinished ordinary piece. Compare the timing, final positions, and resource totals on both clients. Repeat on a short drag selection. Attempt a repeated recycle order and a protected target and verify that neither causes an extra refund or removal.

### Step 9 guest Bowman recruitment

Protocol 14 forwards the stock Bowman recruit button by shared producer ID. The host checks its current recipe, unlocks, production queue, and affordability before queueing the Bowman through the native production system. The host publishes the shared stockpile and the finished Bowman through the existing world replication. [Recruitment investigation](investigation.md#guest-bowman-recruitment)

For the player-run check, use the guest to select a shared producer that offers a Hogar Bowman. Record both stockpiles, recruit one Bowman, then let the host finish production. Verify one accepted order, one stock charge, one new host unit ID, and one guest replica for that ID. Select and move the Bowman from the guest. Repeat with insufficient resources and confirm that the host neither charges nor spawns a unit for the rejected purchase.

The player-run Forgotten Glade test verified the rejected unfunded request and a successful guest purchase. Host order `7` charged 60 wood, 45 oxygen, and one mineral once. The guest matched those deductions and received one replica for Bowman `3649`. The move on this newly recruited unit remains open. [Recruitment retest](investigation.md#guest-bowman-recruitment)

### Step 9 guest production queue UI

Protocol 15 mirrors the host’s queued recipes and elapsed training time on each guest production building. The guest displays them in Cataclismo’s stock panel. Queue cancellation remains a host action. [Production queue investigation](investigation.md#guest-production-queue-ui)

For the player-run check, select a shared producer on the guest while it is idle and recruit a Bowman. Keep the producer selected and verify the icon and progress appear immediately after the host queues the unit. If resources allow, queue a second unit and check the displayed order. Switch away and reselect the producer, then check that the queue clears as the units finish. Repeat with host-initiated training and host cancellation. Compare both production traces and verify one shared charge and one matching unit ID for each completed order.

### Step 9 guest recruitment for all units

Protocol 16 forwards all unit recipes offered by shared producers. The host checks the exact recipe, unlocks, producer state, queue space, and cost before passing it to native production. Iris also follows the stock availability and global queue restrictions. [All-unit recruitment investigation](investigation.md#guest-recruitment-for-all-units)

For the player-run check, recruit a Bowman and at least one other unit from the guest, then recruit a unit at a different producer when available. Verify the guest queue shows each selected recipe, both clients receive the same unit ID, and both stockpiles reflect each purchase once. Repeat with Iris in a scenario where the stock game offers her. Try a competing order while her first recipe is queued and verify that only one Iris is produced.

The protocol 16 player-run check verified the Bowman and melee unit from producer `3649`. The guest stock queue displayed progress for both. Both clients received Bowman `3650` and melee unit `3651` and matched one shared consumable charge per recruitment. The second producer and Iris checks remain open. [Protocol 16 retest](investigation.md#guest-recruitment-for-all-units)

### Step 9 guest Stop orders

Protocol 17 sends the stock guest Stop command by shared unit ID. The host runs the stock Stop routine for each named unit. The existing movement snapshots carry the host’s result back to the guest. [Stop investigation](investigation.md#guest-stop-orders)

For the player-run check, put a Bowman and another unit on separate long moves at normal speed. Leave the second unit selected on the host. On the guest, select the Bowman and press the stock Stop command while both are moving. Check one accepted Stop for the Bowman, matching stationary coordinates on both screens, and continued movement by the second unit. Compare the three-second position traces by unit ID and snapshot time. Give the Bowman a new move to confirm he remains controllable after stopping.

### Step 9 guest Bowman attack orders and order guides

Protocol 18 forwards the stock Bowman attack against a living horror using both shared entity IDs. The host runs the native attack. The guest shows active shared move paths, destinations, and marked attack targets using the host’s path and interaction data. [Attack and order guide investigation](investigation.md#guest-bowman-attack-orders-and-order-guides)

For the player-run check, send a host unit and a guest unit on separate moves around an obstacle. Verify their path lines and destination markers on the guest. Then select a single Bowman on the guest and target one horror near another. Compare the received target ID, the red marker, the Bowman’s hit and the horror’s health on both clients. Check that the guest’s native damage count stays at zero and that issuing a new move or killing the horror clears the old target marker. Use the separate Stop test to verify that the other moving unit continues its order.

Protocol 18 verified that a move from either player delivered the path and destination to the guest. Protocol 19 uses Cataclismo’s stock dashed path renderer settings and square destination mesh. For the visual check, compare the guest’s path and destination art against the host’s movement preview from the same camera angle, including a bent route and a move to a deployment spot. Keep the Bowman attack and damage check in the same test phase. [Stock movement preview investigation](investigation.md#stock-guest-movement-preview)

### Step 9 exact guest tile moves

Protocol 20 sends the snapped tile and stock modifier for a guest click. The host checks the exact tile and path, then gives the stock single-unit command. An unavailable tile returns a rejection and preserves the unit’s existing order. [Exact tile movement investigation](investigation.md#exact-guest-tile-moves)

For the player-run check, move a Bowman to an open tile, beside a wall, and onto a reachable elevated tile. Keep another unit moving. Match the requested tile and probed path endpoint with the host and guest arrival traces. While the Bowman is moving, click an occupied tile and an unreachable tile. Verify **Requested tile unavailable** and confirm he continues the previous move. Repeat with the stock modifier and an active host deployment preview. Keep the stock path and destination marker comparison in this run.

The protocol 20 retest reached the clicked tile, then stock deployment recovery shifted the destination one tile along +X. Protocol 21 positions the native preview before committing and blocks adjacent-tile retries for that exact guest order. Repeat the Bowman move to `(50,33,96)` and check that the marker remains centered at X/Z `(50.5,96.5)` through arrival. Compare the initial path, the host’s reservation, and where both clients show the Bowman deployed. [Tile offset retest and fix](investigation.md#centered-tile-preview-and-deployment-retry)

### Step 9 guest Deploy and Undeploy

Protocol 22 forwards explicit Deploy and Undeploy requests through the host’s stock command paths. The player-run check confirmed that right-click move-and-deploy replicates the Bowman’s position, animation, and range data. Cataclismo hides the standalone capabilities in this build and assigns neither a default shortcut. Exposing them to the guest is required before testing the explicit commands. [Deployment investigation](investigation.md#guest-deploy-and-undeploy)

Once the controls are available, use guest Deploy to place a Bowman on a reachable wall tile while the host has another unit selected. Compare the centered destination, settled unit, deployed pose, and range. Select and deselect the Bowman on each client independently and compare the range. Use guest Undeploy, watch both pack-up animations and the range disappear, then give the Bowman a new move. Check the second unit’s order and the guest damage counter.

### Step 9 guest Dismiss

Protocol 23 sends the stock Dismiss command by shared unit ID. The host checks that the unit is alive, belongs to the shared faction, and has the Dismiss capability. The host runs the stock command and sends the resulting removal to the guest. Both players can use Dismiss from their own selection. [Dismiss investigation](investigation.md#guest-dismiss-orders)

For the player-run check, select one expendable Bowman on the guest and leave another unit selected on the host. Click **Dismiss** and verify that the same Bowman disappears on both screens, can no longer be selected, and leaves no combat corpse. Check one host dispatch and one guest removal for the same ID. Dismiss another expendable unit from the host to verify the reverse direction.

### Step 9 guest Iris shield

Protocol 24 lets the guest aim Iris’s stock shield and send the confirmed tile to the host. The host validates Iris’s availability and the target and runs the stock cast. The guest’s shield button reads the host cooldown, and shield visuals use the host game clock. [Iris shield investigation](investigation.md#guest-iris-shield)

For the player-run check, select a deployed Iris on the guest in a Skirmish where her shield is unlocked. Choose the shield ability and confirm a reachable tile near allied units. Compare the cast, shield center and size, expiration, and cooldown on both screens. Try a second cast during cooldown, then cast once more after it expires. Repeat from the host. Change the host’s game speed with a shield active and compare the guest’s visual duration and cooldown. Check that the guest damage and native economy counters stay at zero.

### Step 9 remaining stock abilities

Protocol 25 wires Iris’s Sunderbolt or Tempest and Summon, plus the Citadel’s Headquarters Defense and Mistleap. Automatic unit skills trigger on the host and show their stock cooldown on the guest. Each skill retains its stock unlock and cooldown rules. [Ability investigation](investigation.md#guest-stock-abilities)

For the player-run check, use a Skirmish where the chosen ability is unlocked. Cast an Iris area attack and compare the impact location and damage. Summon once and compare the units and their expiry. Cast Headquarters Defense from the guest and check the damage near the Citadel. Aim Mistleap over allied units and check that the intended group arrives at the Citadel while the host’s input mode stays in place. Compare each skill’s cooldown separately. In the wave test, watch a Bowman’s automatic skill trigger and check the guest’s cooldown and damage counter. Repeat one cast from the host and retest Iris’s shield.

### Step 9 guest spell visuals

Protocol 28 corrects the pooled area spell particle capture for Tempest, Sunderbolt, and Headquarters Defense. It also captures Summon’s separate spawn ring, Mistleap’s Citadel arrival particle, and healing and corrosive shield visuals. [Spell visual investigation](investigation.md#guest-spell-visuals)

Cast Tempest from the guest first. Compare the visible impacts at the same tile and match each host cue ID with the guest’s asset and active particle count. Check that the guest damage counter stays at zero. Repeat for Sunderbolt and Headquarters Defense when available. Check Summon’s prep and spawn ring, both ends of Mistleap, and the standard, healing, and corrosive shield variants. Record which effects are actually visible and which only have packet or asset evidence.

### Host cheat menu

Protocol 26 adds **Host cheats** to the co-op HUD when a shared Skirmish is ready. The resource grant uses the host’s native stockpile setter with cap bypass. Approved building and recipe IDs are sent to the guest, and skill ranks use the existing shared ability state. [Host cheats investigation](investigation.md#host-cheat-menu)

In a fresh Skirmish, add `500` Wood and `100` Oxygen where the map has Oxygen. Compare the host’s grant receipt and both stockpiles. Confirm the guest has no cheat controls. Unlock each category and use a newly available piece, unit, and ability from the guest. Compare the stock cost or cooldown on both clients. Repeat the grants, check an existing and an unchosen ability branch, then return to the menu and start a fresh match to check that the unlocks clear.

### Host Prosperity and Mistfuel cheats

Protocol 27 adds **Unlock next Prosperity level** and **Mistfuel** to Host cheats. Advance from Prosperity I to II and compare the level, stock rewards, and construction and recruitment menus on both clients. Repeat to the map maximum and verify that another click awards nothing. Add Mistfuel while some is committed, then build an item with a Mistfuel cost from the guest. Check that both clients show the same capacity and remaining Mistfuel. [Prosperity and Mistfuel investigation](investigation.md#host-prosperity-and-mistfuel-cheats)

### Step 9 wave countdown and active indicator

Protocol 29 sends the host’s wave countdown, active wave, stock indicator highlight, and clock dial to the guest. Both co-op HUDs display the host’s time to the wave. The guest’s stock wave slots and dial use that shared state while its simulation stays paused. [Wave HUD investigation](investigation.md#guest-wave-countdown-and-active-indicator)

In a stock Skirmish, compare the countdown, clock dial, and highlighted wave on both screens. Start wave one from the host and check that both co-op HUDs say **Wave 1 active**. Finish the wave and check the next countdown or completion state. Repeat with host fast-forward and the host’s skip-to-wave control. Confirm that the same guest controls leave the host’s countdown unchanged and that guest wave-start and native damage counters stay at zero. Spell visual retests are deferred at the player’s request.

### Step 9 stock objectives

Protocol 31 synchronizes every main and optional objective registered by the host. The guest’s stock panel mirrors which rows are visible, their progress text, and their completion or failure. All six authored Skirmish quest collections use **Defend the Citadel at all costs**. [Objective investigation](investigation.md#guest-main-and-optional-objectives)

In Forgotten Glade, compare that row at `0/N` and after the first completed wave at `1/N`. Finish one match and lose the Citadel in another to compare the completed and failed states. If a scenario registers additional objectives, compare when each row appears, its progress, and its result on both clients. Mixed main and optional rows passed the isolated check. The live comparison is pending.

### Step 9 shared fog of war

Protocol 32 sends the host's native fog grid and non-player unit visibility to the guest. The guest's stock renderer keeps explored terrain visible in partial fog after the shared faction loses sight. Stock entity callbacks hide or reveal enemies from the host sample, even when the guest is still interpolating their positions. The player deferred objective testing and skipped stock result screens. [Fog investigation](investigation.md#shared-skirmish-fog-of-war)

Move a Bowman from the guest into unexplored terrain. Compare the newly revealed area on both screens, then pull the Bowman back. Verify the terrain stays explored and a surviving enemy outside sight stops rendering and can no longer be targeted in the same visibility transition on both clients. Repeat just inside the sight boundary and from different camera angles. Compare grid revision and checksum along with the enemy ID and fog value in both logs. The isolated checks are complete. This visual and targeting comparison is pending.

### Step 9 Master building placement

The fog test exposed a placement restriction on the guest's Master Quarry and Master Sawmill. Protocol 33 carries the selected improvement through the ordinary host planner and applies it to the guest's new structure. Place both Master pieces from the guest after unlocking their stock requirements. Confirm that both screens show the Master variants and matching progress, and compare the cost on both clients. Repeat with an ordinary piece of the same type and an invalid Master placement. [Placement investigation](investigation.md#guest-master-quarry-and-master-sawmill-placement)

### Step 9 co-op controls and research

Protocol 34 connects the stock rebuild button to host readiness, sends group moves through the matching native route, syncs producer rally points, and handles stock research, in-place improvements, and paid Prosperity. Both clients loaded the protocol at startup. [Implementation evidence](investigation.md#rebuild-readiness-group-movement-rally-points-and-upgrades) · [Stock upgrade catalog](upgrade-catalog.md)

In a shared Skirmish, rebuild on the first click after dawn and repeat across two cycles. Compare guides for an ordinary group, a full selection, and a single exact-tile order. Set a rally through both controls and train a unit. Check a target, an invalid tile, and reset. Research at each eligible producer family and compare queue progress, effects, one charge or refund, and shared Military Capacity. Finish one paid Prosperity tier and improve one existing building. Collect the inventory lines on all six maps to confirm their active producer and prerequisite entries.

### Step 10 live Skirmish reconnect

Relaunch both clients on protocol 37 and start a private stock Skirmish. While a wave is active, return the guest to the main menu or close its game. On the host, move a unit, make a purchase, and change a structure while the guest is away. From the guest menu, choose **Rejoin live Skirmish** if the lobby is still joined, or accept a fresh Steam invite from the host's co-op HUD. Compare the current world, wave, fog, worker assignments, and stockpile, then send one new guest order. Repeat during snapshot loading and verify that work accepted before disconnect appears once and stale pending orders do not execute after the rejoin. [Reconnect evidence](investigation.md#live-skirmish-reconnect)

### Step 10 load a host Skirmish save

Relaunch on protocol 38, verify the private party connection, and leave the guest at the main menu. On the host, load an existing built-in Skirmish save using the stock menu. Check that the guest joins automatically after the host finishes loading. Compare moved units, removed or rotated stock structures, added buildings, resources, research, wave progress, and explored fog. Then issue a new guest order and verify it runs once. Repeat with the guest leaving the party during the load and rejoining from a fresh invite. [Save continuation evidence](investigation.md#co-op-skirmish-save-continuation)

### Protocol 41 guest resync, unit placement, and wall toughness

Use protocol 41 on both PCs. Move two units of the same type apart on the host before the guest joins or rejoins. Compare their identity, position, facing, and selection hit boxes when **Shared Skirmish ready** appears. Repeat after loading a host save.

Use **Resync Match** on the guest during a wave. While the guest reloads, move a unit, advance research, and remove a structure on the host. Check that the host keeps playing, the removed structure stays gone on the guest, and the guest can send one new order after resync. Compare resources, research, queues, rally flags, objectives, wave state, and explored fog.

Build a wall from the guest, add and remove neighboring pieces that change its toughness, and let enemies damage a section. Compare stock models, toughness, current HP, and maximum HP on both screens after each change and after resync. With `TraceGameplay` on, compare the matching entity IDs and snapshot stamps in both logs. [Investigation notes](investigation.md#guest-resync-unit-poses-and-wall-toughness)
