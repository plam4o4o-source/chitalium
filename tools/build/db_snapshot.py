"""Сравнение на базата преди и след обновяване (само за проверката в CI; данните са синтетични).

  python db_snapshot.py save      база  файл.db                 – цялостно копие през SQLite (вкл. -wal)
  python db_snapshot.py compare   преди.db  след.db             – всеки запис отпреди трябва да е същият
  python db_snapshot.py login     база  потребител  парола      – вход с парола във формата на 2.5.1
  python db_snapshot.py hash      база  потребител              – показва броя итерации на записаната парола
"""
import base64
import hashlib
import os
import sqlite3
import sys

# Колони, които програмата обновява при обикновено стартиране и вход.
VOLATILE = {"Users": {"LastLoginAt", "FailedLogins", "LockedUntil"}}
# Настройки, които се менят от самите автоматични задачи.
VOLATILE_SETTINGS = ("backup.last", "update.last", "updates.last", "restoreTest.last", "mirror.last")


def rows(db, table):
    skip = VOLATILE.get(table, set())
    cols = [c[1] for c in db.execute(f'PRAGMA table_info("{table}")') if c[1] not in skip]
    names = ", ".join(f'"{c}"' for c in cols)
    return cols, set(db.execute(f'SELECT {names} FROM "{table}"'))


def tables(db):
    return [t for (t,) in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name")]


def save(source, target):
    src, dst = sqlite3.connect(source), sqlite3.connect(target)
    src.backup(dst)
    dst.close()
    src.close()


def compare(before, after):
    a, b = sqlite3.connect(before), sqlite3.connect(after)
    if (state := b.execute("PRAGMA integrity_check").fetchone()[0]) != "ok":
        sys.exit(f"Повредена база след обновяването: {state}")
    problems, total = [], 0
    present = set(tables(b))
    for table in tables(a):
        if table not in present:
            problems.append(f"липсва таблицата {table}")
            continue
        cols, old = rows(a, table)
        new_cols, new = rows(b, table)
        if missing := set(cols) - set(new_cols):
            problems.append(f"{table}: липсват колони {sorted(missing)}")
            continue
        if new_cols != cols:  # добавени колони – сравняват се само старите
            names = ", ".join(f'"{c}"' for c in cols)
            new = set(b.execute(f'SELECT {names} FROM "{table}"'))
        lost = old - new
        if table == "Settings":
            key = cols.index("Key")
            lost = {r for r in lost if not str(r[key]).startswith(VOLATILE_SETTINGS)}
        total += len(old)
        for row in sorted(lost, key=repr)[:5]:
            problems.append(f"{table}: променен или изгубен запис {dict(zip(cols, row))}"[:400])
        if len(lost) > 5:
            problems.append(f"{table}: … общо {len(lost)}")
        print(f"  {table}: {len(old)} записа, нови {len(new - old)}")
    if total < 100:
        problems.append(f"само {total} записа – проверката не доказва нищо")
    if problems:
        sys.exit("Данните се различават:\n  " + "\n  ".join(problems))
    print(f"Всичките {total} записа отпреди обновяването са същите.")


def login(path, user, password):
    salt = os.urandom(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 210_000, 32)
    stored = f"pbkdf2-sha256$210000${base64.b64encode(salt).decode()}${base64.b64encode(key).decode()}"
    db = sqlite3.connect(path)
    with db:
        done = db.execute("UPDATE Users SET PasswordHash = ?, MustChangePassword = 0, IsActive = 1 WHERE UserName = ?", (stored, user)).rowcount
        db.execute("DELETE FROM Settings WHERE Key = 'security.requireLogin'")
        db.execute("INSERT INTO Settings (Key, Value) VALUES ('security.requireLogin', 'True')")
    if done != 1:
        sys.exit(f"Няма потребител {user}")


def iterations(path, user):
    (stored,) = sqlite3.connect(path).execute("SELECT PasswordHash FROM Users WHERE UserName = ?", (user,)).fetchone()
    print(stored.split("$")[1])


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    {"save": save, "compare": compare, "login": login, "hash": iterations}[sys.argv[1]](*sys.argv[2:])
