# Implementace LFU/LRU Cache pro Mapové Dlaždice

Tento dokument popisuje hybridní **LFU (Least Frequently Used)** a **LRU (Least Recently Used)** algoritmus navržený pro efektivní ukládání mapových dlaždic v prostředí s omezenou pamětí (např. `localStorage` na mobilních zařízeních s IE11).

---

## Proč chytrý algoritmus?
Běžná FIFO (First-In-First-Out) nebo čistá LRU cache má u map zásadní problém: **"Scrollovací amnézie"**. 

Pokud má uživatel v paměti uložené své domovské město a pak prstem přejede mapu o 500 km dál, stáhne se obrovské množství nových (ale jednorázových) dlaždic. Ty by u hloupé cache okamžitě přepsaly důležitá data domovského města. 

Tento algoritmus tomu brání sledováním **četnosti zobrazení** (frekvence) a porovnávacím prahem.

---

## 1. Konfigurace (Konstanty)

Na začátku skriptu definujeme tři hlavní limity:

* `CACHE_LIMIT = 700` — Maximální počet fyzicky uložených dlaždic v paměti.
* `STATS_LIMIT = 8000` — Maximální počet záznamů v historii popularity.
* `REPLACEMENT_THRESHOLD = 1` — O kolik musí být nová dlaždice populárnější než nejslabší existující, aby ji nahradila.

---

## 2. Sledování popularity (Sběr dat v `createTile`)

Ke každé dlaždici (i k té, která se nakonec neuloží do disku) si zapisujeme statistiky do objektu `mapCache_stats`:
* `c` (Count): Počet zobrazení.
* `t` (Time): Timestamp posledního zobrazení.

Aby objekt neustále nerostl, aplikujeme na něj **LRU čištění** — pokud počet klíčů překročí `STATS_LIMIT`, seřadíme je podle času a smažeme 5 % nejstarších.

### Implementační kód:
```javascript
// Generování unikátního ID dlaždice
var tileId = (this.options.layerName || "tile") + "_" + coords.z + "_" + coords.x + "_" + coords.y;

// 1. Načtení statistik
var stats = JSON.parse(localStorage.getItem('mapCache_stats') || "{}");

// 2. Inkrementace počtu zobrazení a aktualizace času
stats[tileId] = { 
    c: (stats[tileId] ? stats[tileId].c : 0) + 1, 
    t: Date.now() 
};

// 3. LRU pojistka proti přetečení statistik
var keys = Object.keys(stats);
if (keys.length > STATS_LIMIT) {
    keys.sort(function(a, b) { return stats[a].t - stats[b].t; });
    var toDrop = Math.floor(STATS_LIMIT * 0.05);
    for (var i = 0; i < toDrop; i++) {
        if (keys[i] !== tileId) {
            localStorage.removeItem('mapCache_tile_' + keys[i]);
            delete stats[keys[i]];
        }
    }
}
localStorage.setItem('mapCache_stats', JSON.stringify(stats));