# Stock Skirmish upgrade catalog

The ship asset inventory is from Steam build `26567702`. `sharedassets4.assets` path ID `5029` at `0x1C9BDB0` references 27 potential player technologies, 15 improvement types, and 22 skill ranks. The preset also contains separate market trade and enemy entries. `RecipesCollectionData` is path ID `4862` at `0x1C792E0` in the same file. [Extracted names, IDs, and producer references](<C:/Users/ASUS/AppData/Local/CataclismoMP/protocol34-stock-upgrade-asset-inventory.txt:1>) · [Official improvement names](https://wiki.hoodedhorse.com/Cataclismo/Improvements)

| Producer or purchase path | Player research in the Skirmish preset | Native producer evidence |
| --- | --- | --- |
| Citadel | Four dormitory tiers for Military Capacity | `218982`, four `RecipeType_EconomyImprovement_Millitary_Increase` ranks |
| Barracks | Bowman damage, Lobber health, Captor target count, and shared Barracks range and sight | `219010–219011`, `Archer`, `Bowler`, `Retiarius`, and `BarrackUnits` |
| Bomber's Workshop | Cannoneer area and Ballista improvement | `219012–219013`, `AoERadius_Cannon` and `Ballista` |
| Elite's Quarters | Hunter and two eligible Partisan research entries | `218995`, `Scout`, `Crusader_Burst`, and `Crusader_SingleShot` |
| Masonry Guild | Three masonry tiers, trap health, and building sight | `218996`, `RobustnessMaxHealth`, `Traps`, and `FoWRange_Lamps` |
| Warehouse and Master Warehouse | Two wood, two stone, and two mineral output upgrades | Recipe assets `220446–220451`, stock producer association from the official catalog |
| Air Silo | Two Oxygen upkeep reductions | `218992`, two `Units_OxygenIntake` ranks |
| Market | Fee reduction where the scenario exposes it | `218991`, `RecipeType_Research_EconomyImprovement_Market_FeeReduction-01` |
| Ordinary structures with a stock improvement recipe | Shelter, slowing defense, quarry, oxygen gatherer, sawmill, raw-resource storage, two burning variants, two spark variants, two banners, two piercers, and the supply-chain gatherer | Recipe assets `220452–220466`; producer master-data links are in the extracted inventory |
| Prosperity control | Paid next-tier research | `TryBuyNextGloryResearch` at `0x7E40C0` and stock level assets |

The selector collection in `resources.assets` at path ID `221319` points to these six stock maps. Every map references the common Skirmish building restrictions and the two base Iris technologies. The authored differences below affect availability or initial state.

| Stock scenario | Asset path ID and offset | Additional authored references |
| --- | --- | --- |
| `Skirmish_01` | `221324`, `0xA9A9C190` | Roof restrictions |
| `Skirmish_02` | `221325`, `0xA9A9C4B0` | Rain technology |
| `Skirmish_03` | `221326`, `0xA9A9C7D0` | Roof restrictions, Depths sight technologies, second Iris health and area-attack technologies |
| `Skirmish_04` | `221327`, `0xA9A9CB20` | Roof restrictions |
| `Skirmish_05` | `221328`, `0xA9A9CE40` | Rain technology |
| `Skirmish_06` | `221329`, `0xA9A9D160` | Roof restrictions, Depths sight technologies, second Iris health and area-attack technologies |

On each protocol 34 host load, `Co-op upgrade inventory` records exact eligible recipe keys, result keys, catalog producer types, and prerequisite condition assets from the active scenario tree. `Co-op upgrade producer` records the effective recipe list as each producer and Master variant enters play. These live observations will confirm the active purchase list for each map. The asset records above verify authored entries and filters.
