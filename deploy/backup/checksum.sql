-- slice-05.md, "The checksum has one definition": every table in every non-system schema, the
-- list read from the catalog, one line each: table <schema.name> <rows> <md5>. Used by the backup's
-- manifest, the restore's step 6 and the drill.
--
-- The settings fix the rows' text form, which otherwise moves with the session (DBS-4, EXECUTED).
-- coalesce makes an empty table's checksum md5(''), never NULL. x.*, not x: in a table with a
-- column named x, x::text would be that column (R2-DBS-6).
SET TimeZone = 'UTC';
SET DateStyle = 'ISO, YMD';
SET IntervalStyle = 'postgres';
SET bytea_output = 'hex';
SET extra_float_digits = 1;

SELECT format(
         $f$SELECT %L || count(*) || ' ' || md5(coalesce(string_agg(x.*::text, E'\n' ORDER BY x.*::text COLLATE "C"), '')) FROM %I.%I x$f$,
         'table ' || n.nspname || '.' || c.relname || ' ', n.nspname, c.relname)
  FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace
 WHERE c.relkind IN ('r', 'p')
   AND n.nspname NOT IN ('pg_catalog', 'information_schema')
   AND n.nspname !~ '^pg_'
 ORDER BY n.nspname COLLATE "C", c.relname COLLATE "C"
\gexec
