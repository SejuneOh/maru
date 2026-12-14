-- One row per tools/call an AI tool (MCP client) makes, so usage can be counted per client and day. mcp_clients keeps only
-- last_used_at. Rows older than Maintenance:McpToolCallRetentionDays (90 by default) are deleted by the periodic cleanup,
-- which runs on the sync role.
alter table mcp_clients add constraint mcp_clients_tenant_id_key unique (tenant_id, id);

create table mcp_tool_calls (
  id        uuid primary key default gen_random_uuid(),
  tenant_id uuid not null,
  client_id uuid not null,
  tool      text not null,
  called_at timestamptz not null default now(),
  ok        boolean not null,
  foreign key (tenant_id, client_id) references mcp_clients (tenant_id, id) on delete cascade
);

create index mcp_tool_calls_client_called on mcp_tool_calls (tenant_id, client_id, called_at);
create index mcp_tool_calls_called on mcp_tool_calls (called_at);

alter table mcp_tool_calls enable row level security;
alter table mcp_tool_calls force row level security;
create policy tenant_isolation on mcp_tool_calls
  using (tenant_id = app_tenant_id()) with check (tenant_id = app_tenant_id());

grant select, insert, delete on mcp_tool_calls to workboard_sync;
grant select, insert on mcp_tool_calls to workboard_app;
