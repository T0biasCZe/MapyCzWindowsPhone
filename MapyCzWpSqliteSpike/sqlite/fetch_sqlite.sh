#!/bin/sh
# Downloads the SQLite 3.54.1 amalgamation into this folder (sqlite3.c, sqlite3.h).
cd "$(dirname "$0")" || exit 1
curl -s -o amalg.zip https://www.sqlite.org/2026/sqlite-amalgamation-3540100.zip && unzip -o -q amalg.zip \
  && mv sqlite-amalgamation-3540100/sqlite3.c sqlite-amalgamation-3540100/sqlite3.h . \
  && rm -rf sqlite-amalgamation-3540100 amalg.zip && echo "ok"
