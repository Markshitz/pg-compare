#!/bin/bash
export PGHOST=127.0.0.1 PGPORT=${HPORT:-54330} PGUSER=postgres
cd "$(dirname "$0")"
for d in h_src h_dst h_clone; do psql -X -q -c "drop database if exists $d" >/dev/null 2>&1; done
psql -X -q -c "drop role if exists lowpriv" -c "create role lowpriv login" -c "grant pg_read_all_data to lowpriv" >/dev/null 2>&1
for d in h_src h_dst; do psql -X -q -c "create database $d encoding 'UTF8' template template0 lc_collate 'C.UTF-8' lc_ctype 'C.UTF-8'" >/dev/null 2>&1; done
psql -X -q -d h_src -f setup_src.sql 2>&1 | grep -i error
psql -X -q -d h_dst -f setup_dst.sql 2>&1 | grep -i error
exit 0
