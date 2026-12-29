"""Generate HermesProxy/CSV/CreatureFamilyByEntry1.csv: the CreatureFamily of every 1.12 creature that has one.

The proxy sizes a unit from, among other things, its creature template's family (see
HermesProxy/World/UnitScale.cs). The family is in the server's creature query answer, which the
proxy has not seen the first time it meets an entry after a start. This table is what it assumes
until the answer arrives; the answer always wins.

Source: the vmangos world database (https://github.com/vmangos/core, release `db_latest`,
`db-sqlite-*.zip`, file `mangos.sqlite`), table `creature_template`, column `pet_family`, taking
for each entry the row with the highest `patch` that is 10 or less (game version 1.12).

Usage:
    python scripts/gen-creature-family-csv.py <path to mangos.sqlite> HermesProxy/CSV
"""
import os
import sqlite3
import sys


def main() -> None:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    database, out_dir = sys.argv[1], sys.argv[2]
    con = sqlite3.connect(database)
    families = {}
    for entry, patch, family in con.execute(
            "select entry, patch, pet_family from creature_template where patch <= 10 order by entry, patch"):
        families[entry] = family          # ascending patch: the last row per entry is the newest
    con.close()

    rows = sorted((entry, family) for entry, family in families.items() if family)
    path = os.path.join(out_dir, "CreatureFamilyByEntry1.csv")
    with open(path, "w", encoding="utf-8", newline="") as out:
        out.write("Entry,Family\r\n")
        for entry, family in rows:
            out.write(f"{entry},{family}\r\n")
    print(f"{path}: {len(rows)} creatures with a family, of {len(families)}")


if __name__ == "__main__":
    main()
