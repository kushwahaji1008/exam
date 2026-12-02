import http from 'k6/http';
import ws from 'k6/ws';
import { Counter, Trend } from 'k6/metrics';

export const wsConnectErrors = new Counter('ws_connect_errors');
export const wsHandshakeDuration = new Trend('ws_handshake_ms', true);

const RECORD_SEP = '\u001e';

function toWsBase(httpBase) {
  return httpBase
    .replace(/^https:\/\//i, 'wss://')
    .replace(/^http:\/\//i, 'ws://')
    .replace(/\/+$/, '');
}

/**
 * Negotiates and maintains an authenticated SignalR WebSocket connection for the durationMs window.
 */
export function openSignalRSession(baseUrl, hubPath, token, durationMs) {
  const start = Date.now();
  const negotiateUrl = `${baseUrl}${hubPath}/negotiate?negotiateVersion=1`;
  const negRes = http.post(negotiateUrl, null, {
    headers: {
      Authorization: `Bearer ${token}`,
      'Content-Type': 'application/json',
    },
    tags: { endpoint: 'signalr_negotiate', hub: hubPath },
  });

  if (negRes.status !== 200) {
    wsConnectErrors.add(1, { stage: 'negotiate', hub: hubPath });
    return false;
  }

  let connectionToken = '';
  try {
    const body = negRes.json();
    connectionToken = body.connectionToken || body.connectionId || '';
  } catch (_) {
    wsConnectErrors.add(1, { stage: 'negotiate_parse', hub: hubPath });
    return false;
  }

  const wsUrl = `${toWsBase(baseUrl)}${hubPath}?id=${encodeURIComponent(connectionToken)}&access_token=${encodeURIComponent(token)}`;
  let connected = false;

  const res = ws.connect(wsUrl, { tags: { endpoint: 'signalr_ws', hub: hubPath } }, function (socket) {
    socket.on('open', function () {
      // SignalR JSON Hub Protocol handshake
      socket.send(JSON.stringify({ protocol: 'json', version: 1 }) + RECORD_SEP);
    });

    socket.on('message', function (msg) {
      if (!connected && msg.indexOf(RECORD_SEP) !== -1) {
        connected = true;
        wsHandshakeDuration.add(Date.now() - start, { hub: hubPath });
      }
    });

    socket.on('error', function () {
      wsConnectErrors.add(1, { stage: 'socket_error', hub: hubPath });
    });

    // Send SignalR Ping frame (type: 6) every 10s while connected
    socket.setInterval(function () {
      socket.send(JSON.stringify({ type: 6 }) + RECORD_SEP);
    }, 10000);

    socket.setTimeout(function () {
      socket.close();
    }, durationMs);
  });

  if (!res || res.status !== 101) {
    wsConnectErrors.add(1, { stage: 'upgrade', hub: hubPath });
    return false;
  }

  return connected;
}
