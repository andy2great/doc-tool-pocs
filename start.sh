#!/bin/bash

# Run original OnlyOffice entrypoint in background (it blocks on tail -F at the end)
/app/ds/run-document-server.sh &

# Wait for supervisord and ds:docservice to be fully running
echo "[init] Waiting for OnlyOffice services to start..."
until supervisorctl status ds:docservice 2>/dev/null | grep -q RUNNING; do
  sleep 3
done

echo "[init] Applying private IP configuration..."
JSON="/var/www/onlyoffice/documentserver/npm/json -q -f /etc/onlyoffice/documentserver/local.json"
${JSON} -I -e "this.services.CoAuthoring['request-filtering-agent'] = {allowPrivateIPAddress: true, allowMetaIPAddress: true}"

supervisorctl restart ds:docservice ds:converter > /dev/null
supervisorctl start ds:example > /dev/null

echo "[init] OnlyOffice ready at http://localhost/example"

# Keep container alive (wait for background entrypoint which never exits)
wait
