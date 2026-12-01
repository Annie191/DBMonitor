#!/bin/bash
set -eu
# Generated hexadecimal secrets only; do not interpolate arbitrary strings into SQL.
[[ "$DBMONITOR_PASSWORD" =~ ^[A-F0-9]{32,48}$ ]]
[[ "$REPLICATION_PASSWORD" =~ ^[A-F0-9]{32}$ ]]
MYSQL_PWD="$MYSQL_ROOT_PASSWORD" mysql --protocol=socket -uroot <<SQL
SET SESSION sql_log_bin=0;
CREATE USER 'dbmonitor'@'%' IDENTIFIED BY '$DBMONITOR_PASSWORD' REQUIRE SSL;
GRANT REPLICATION CLIENT ON *.* TO 'dbmonitor'@'%';
CREATE USER 'repl'@'%' IDENTIFIED BY '$REPLICATION_PASSWORD' REQUIRE SSL;
GRANT REPLICATION SLAVE ON *.* TO 'repl'@'%';
SQL
