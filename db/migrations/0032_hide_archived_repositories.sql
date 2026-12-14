-- Archived repositories (archived on GitHub, or set aside by the sync when another repository took their name)
-- are hidden from the board the same way deselected ones are: their mirrored issues are kept but drop out of
-- issue_status, so every list and count that joins it stops showing them.

create or replace view issue_status with (security_invoker = true) as
select a.issue_id, a.tenant_id, a.status, a.category
  from issue_status_all a
  join issues i on i.tenant_id = a.tenant_id and i.id = a.issue_id
  join repositories r on r.id = i.repository_id and r.sync_enabled and not r.archived;
