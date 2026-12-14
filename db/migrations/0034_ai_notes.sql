-- Notes and classifications an AI tool (MCP client) leaves on an issue. They live only in Maru; nothing is written to GitHub.
-- kind 'note' is free text in body; kind 'classify' carries its label in extra ({"label": "..."}) and an optional reason in body.
create table ai_notes (
  id            uuid primary key default gen_random_uuid(),
  tenant_id     uuid not null references tenants(id) on delete cascade,
  issue_id      uuid not null,
  kind          text not null check (kind in ('note', 'classify')),
  body          text not null default '',
  extra         jsonb,
  mcp_client_id uuid references mcp_clients(id) on delete set null,
  member_id     uuid,
  created_at    timestamptz not null default now(),
  foreign key (tenant_id, issue_id) references issues (tenant_id, id) on delete cascade,
  foreign key (tenant_id, member_id) references members (tenant_id, id) on delete set null (member_id)
);

create index ai_notes_issue on ai_notes (tenant_id, issue_id, created_at desc);

alter table ai_notes enable row level security;
alter table ai_notes force row level security;
create policy tenant_isolation on ai_notes
  using (tenant_id = app_tenant_id()) with check (tenant_id = app_tenant_id());

grant select, insert, update, delete on ai_notes to workboard_sync;
-- The API only adds notes; they are removed with their issue or company.
grant select, insert on ai_notes to workboard_app;
