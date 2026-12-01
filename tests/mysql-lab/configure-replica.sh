#!/bin/bash
set -eu
[[ "$REPLICATION_PASSWORD" =~ ^[A-F0-9]{32}$ ]]
# Invoke explicitly on this lab's replica only, after both containers are healthy.
MYSQL_PWD="$MYSQL_ROOT_PASSWORD" mysql --protocol=socket -uroot <<SQL
STOP REPLICA;
CHANGE REPLICATION SOURCE TO SOURCE_HOST='mysql-primary',SOURCE_PORT=3306,
SOURCE_USER='repl',SOURCE_PASSWORD='$REPLICATION_PASSWORD',SOURCE_AUTO_POSITION=1,
SOURCE_SSL=1,SOURCE_SSL_CA='/tls/ca.pem',SOURCE_SSL_VERIFY_SERVER_CERT=1;
START REPLICA;
SET GLOBAL read_only=ON;
SET GLOBAL super_read_only=ON;
SQL
