ALTER TABLE calendar_events ADD COLUMN is_freebusy_block INTEGER NOT NULL DEFAULT 0;

-- CalDAV previously dropped marked free/busy blocks during sync. Clear CalDAV
-- sync state once so existing blocks are fetched into the local database.
DELETE FROM sync_state
WHERE resource_type LIKE 'calendar:%'
  AND substr(resource_type, 10) IN (
      SELECT substr(resource_type, 16) FROM sync_state WHERE resource_type LIKE 'calendar-etags:%'
  );

DELETE FROM sync_state WHERE resource_type LIKE 'calendar-etags:%';
