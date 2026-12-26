-- The free/busy sink finds its blocks through a marker on each event,
-- so the shadow records under 'freebusy-sink:*' have no reader.
DELETE FROM sync_state WHERE resource_type LIKE 'freebusy-sink:%';
