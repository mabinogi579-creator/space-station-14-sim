# Colony job catalog

What every job on the station can actually do in SS14, drawn from the in-game guidebook
(`Resources/ServerInfo/Guidebook`) and the SS14 wiki, mapped to the real game mechanics the colonists use and
to how each job feeds the others. This is the reference for giving colonists work: every job function here
should eventually be something the AI does on its own, with real items, machines and tools, never faked.

Status: **Done** = colonists do it now. **Next** = queued. Blank = not started.

Rules for every job function:
- **No sequences.** A job function is an option a person can take, never a step in a script. Each option is
  worth something to the department's goal given what they know (how urgent things are, what's broken), costs
  effort and risk, and is weighed against everything else they could do, through their traits, mood and a bit of
  chance (see `ColonyDutySystem.Choice.cs`). Physical order inside one task (lay the parts before converting them)
  is fine; an order between tasks is not.
- Emergency kit (portable generators, emergency closets, etc.) is only worth reaching for when things are dire.
- Use the real mechanic (the same tool, machine, do-after and checks a player would use).
- Colonists only know what they could see: examine text, consoles, monitors, radio, what they're told.
- Problems are reported and handled in-game (radio, orders from the department head).
- Each function should touch at least one other department (that's where the stories come from).

---

## Engineering (Chief Engineer, Station Engineer, Technical Assistant, Atmospheric Technician)

Keep the station powered, intact and breathable.

### Power: tiers (guidebook: Power, Generators)
Round start runs on SMES battery for 5–10 minutes. Low tiers buy time; high tiers sustain the shift.

| Source | How it's set up | Box has | Status |
|---|---|---|---|
| AME | Controller anchored on HV cable, 3x3 flatpacks converted with a multitool; fuel jar; injection = 2 × cores | 9 parts (1 core), 2 jars | **Done** (build, fuel, check, repair) |
| Solars | Align with the solar console; wire the missing spine to each array's SMES terminal | 4 arrays × 60 panels | **Done** (align, EVA wiring) |
| P.A.C.M.A.N. (emergency) | Wrench onto HV/MV cable, set output to HV, load plasma sheets, start (pull cord), set target power. Super uses uranium. Only worth it when the batteries are nearly flat with nothing else coming | Pacman ×2, Super ×1, sheets in engineering storage | **Done** (as emergency kit) |
| J.R.P.A.C.M.A.N. | Wrench onto LV cable, welding fuel from fuel tanks, start. Powers a room or two (emergency) | ×12 around maintenance | Next (emergency use) |
| Singularity engine | Generator in the field centre; 4 containment field generators (on, 7 tiles apart); emitters on and locked; collectors on, filled with plasma; PA built (MV under power box, anchor parts, LV cable to each, screw panels, scan with console), set level 1–3 | Singularity + tesla generators in storage, 8 field gens, 6 emitters, unfinished PA, 9 collectors, plasma tank/canisters | Next |
| Tesla engine | Same containment and PA; tesla coils around the ball (repair as they're damaged), grounding rods to protect emitters; minimum-size field | 10 coils, 4 rods | Next |
| TEG | Hot loop (plasma burn chamber, scrubbers to TEG), cold loop (radiators on lattice, or freezer), pumps on | TEG + circulators, 2 heat exchangers | Later (atmos-heavy) |
| RTG | Passive HV supply; only from salvage | none | With salvage |

Also: power ramping (brownouts when a source drops out), SMES pass-through, voltage networks
(HV → substation → MV → APC → LV), APC breakers (**Done**: noticing and resetting switched-off APCs).

Engineer power planning (**Done**, as weighed options): the CE reads the power monitor and radios how things
stand; nobody is told what to build. Each engineer weighs every source the station has on what it would add,
how urgent things are, effort and risk, and their own personality.

### Repair and construction (guidebook: Construction, Expanding/Repairing, Spacing)
- Hull breaches: find the hole, lattice (rods) → hull tile (floor tile/steel), then repressurise via air alarm.
- Broken windows, walls, girders, doors; replacing broken lights; rewiring cut cables (wire panels, multitool).
- EVA work: hardsuit + internals (**Done** for solar wiring).

### Atmospherics (Atmospheric Technician)
- Respond to upsets: spacing, fires (cut fuel or oxygen, holofans between firelocks), bad gases.
- Air alarms: modes (fill, scrub, panic siphon), override vents in pressure lockout.
- Gas mining/storage, canisters for other departments (plasma for science/collectors, CO2 for chemistry).
- Set up the TEG; special atmospheres for vox and others.

## Medical (Chief Medical Officer, Medical Doctor, Medical Intern, Paramedic, Chemist)

| Function | Mechanic | Links |
|---|---|---|
| Diagnose | Health analyzer (shows poison, radiation), examine | |
| Treat | Brute: bicaridine / bruise packs. Burn: dermaline / ointment. Toxin: dylovene. Radiation: hyronalin / arithrazine. Airloss: dexalin / inaprovaline. Blood loss: dexalin, iron, blood packs. Bleeding: tranexamic acid, gauze | Berserk victims, accidents, singularity radiation, fires |
| Stabilise | Crit at 100 damage, dead at 200; epinephrine, emergency pens; medical / stasis beds | |
| Revive | Defib under 200 damage (patch with packs and ointment first); morgue trays stop rot | Bodies upset everyone (mood) |
| Cloning | Biomass from reclaimer; scanner + console; last resort | Science |
| Cryo | Freezer loop, cryoxadone, below 170 K; no hardsuits/winter clothes | Atmos sets it up |
| Paramedic | Retrieve injured from anywhere (incl. space), bring to medbay | |
| Chemist | Dispenser → beaker → ChemMaster → pills/bottles; restock medkits; chemicals for botany (EZ nutrient) and the bartender | Botany, bar, cargo |

## Service (Head of Personnel runs it)

| Job | Functions | Links |
|---|---|---|
| Chef | Dough (flour + water), flour from wheat (grinder), cook recipes in the microwave, milk the cow, butcher, mouse traps, hand meals out | Botany (ingredients), mood (fine meals) |
| Botanist | Trays: water, nutrients, seeds, weeds (hoe/spray), harvest, seed extractor; mutagen, cross-pollination | Chef, bar, chemistry, cargo (sales) |
| Bartender | Mix and serve drinks from dispensers | Mood (drinks), botany |
| Janitor | Mop puddles (cart, drain), trash bags, space cleaner, wet floor signs; replace broken lights; mice; restock vendors and emergency closets | Mood (mess), cargo (trash) |
| Chaplain | Chapel, ceremonies, crematorium | Mood (grief, faith) |
| Librarian | Library, books, games | Recreation |
| Clown / Mime / Musician | Entertain: pranks, performances, music | Mood (recreation), annoyance |
| Lawyer | Defends the accused | Security |
| Service Worker / Passenger | Odd jobs, help out, bar chat, renovating | Anything |

## Cargo (Quartermaster, Cargo Technician, Salvage Specialist)

| Function | Mechanic | Links |
|---|---|---|
| Orders | Request computer, approve with money, shuttle to the trade station and back, deliver by invoice | Every department (AME parts, fuel jars, plasma, food...) |
| Make money | Sell anything (appraisal tool), bounties (manifest → crate → sell) | Bounties need goods from other departments |
| Salvage | Magnet pulls (asteroid, debris, wreck); EVA, PKA, pickaxe, ore bag; ore processor; recycler | Materials for science lathes, RTGs for engineering |

## Science (Research Director, Scientist, Research Assistant)

| Function | Mechanic | Links |
|---|---|---|
| Research | R&D server and console, research points, tiers (75% to unlock next) | Unlocks recipes for everyone |
| Lathes | Print unlocked recipes with materials | Materials from cargo and salvage |
| Xenoarchaeology | Artifacts, analyzer + console, triggers | Points; random effects on the station |
| Anomalies | Scanners, vessels, A.P.E.; generator uses plasma; supercritical is catastrophic | Danger to everyone |
| Robotics | Exosuit fabricator, bots (cleanbots etc.), mechs, cyborgs | Help janitor, medical, cargo |

## Security (Head of Security, Warden, Security Officer, Cadet, Detective)

| Function | Mechanic | Links |
|---|---|---|
| Patrol and respond | Stun baton, disabler, cuffs, flashes | Berserk and sabotage breaks |
| Detain | Cells, criminal records console (Wanted / Detained / Paroled) | Lawyer, HoP |
| Investigate (Detective) | Forensic scanner (fingerprints, fibres, DNA), log probe on doors, records computer | Sabotage culprits |

## Command

| Job | Functions |
|---|---|
| Captain | Runs the station, fills gaps, final say; all access |
| Head of Personnel | Job changes and access (ID computer), runs service; disputes |
| Department heads (CE, CMO, HoS, RD, QM) | Run their department: set priorities, give orders, fill staffing gaps, work alongside their people (**Done** for the CE) |
| All heads | Command radio channel, door remote, stamps |

## Silicon
Station AI (doors, cameras, laws), cyborgs (task modules). Later.
