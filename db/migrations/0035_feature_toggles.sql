-- Screen toggles for meeting notes, milestones and the people section. On by default so existing tenants keep
-- what they see today. Turning one off only hides it in the web app; the data and the API stay.

alter table tenant_settings
  add column meetings_enabled   boolean not null default true,
  add column milestones_enabled boolean not null default true,
  add column people_enabled     boolean not null default true;
