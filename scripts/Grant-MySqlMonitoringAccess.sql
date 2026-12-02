-- DBA-reviewed MySQL 8.x template. Replace both placeholders locally.
-- Match the actual Agent source host; do not use '%' for a production account.
-- Grant only REPLICATION CLIENT for the current Demo query set.
CREATE USER 'dbmonitor'@'REPLACE_AGENT_SOURCE_HOST'
  IDENTIFIED BY 'REPLACE_LOCALLY_WITH_GENERATED_PASSWORD' REQUIRE SSL;
GRANT REPLICATION CLIENT ON *.* TO 'dbmonitor'@'REPLACE_AGENT_SOURCE_HOST';
-- No business-table SELECT, PROCESS, SUPER, SYSTEM_VARIABLES_ADMIN or writes.
-- Schema discovery is limited to metadata visible to this identity.
