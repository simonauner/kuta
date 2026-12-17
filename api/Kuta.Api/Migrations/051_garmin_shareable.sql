-- Garmin has had 30 days' notice of showing Garmin data to others (agreement §6.6), so Garmin activities follow the
-- owner's privacy like any other activity. Existing ones stay private until the owner changes them.
alter table activities drop constraint activities_garmin_private;
