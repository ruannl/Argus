import { createServer, type IncomingMessage, type ServerResponse } from "node:http";

/**
 * Minimal account fixture for the public smoke suite. It never touches a real
 * backend: verification and reset succeed unless the token is the sentinel
 * below, which returns the backend's invalid-token error.
 */
const port = 3213;
const invalidToken = "e".repeat(64);

function send(response: ServerResponse, status: number, body: unknown): void {
  response.writeHead(status, { "content-type": "application/json" });
  response.end(JSON.stringify(body));
}

function readBody(request: IncomingMessage): Promise<string> {
  return new Promise((resolve) => {
    let body = "";
    request.on("data", (chunk) => {
      body += chunk;
    });
    request.on("end", () => resolve(body));
  });
}

const server = createServer(async (request, response) => {
  if (request.method === "GET" && request.url === "/health") {
    response.writeHead(200, { "content-type": "text/plain" });
    response.end("ok");
    return;
  }

  if (request.method !== "POST") {
    response.writeHead(404);
    response.end();
    return;
  }

  let payload: { token?: string } = {};
  try {
    payload = JSON.parse(await readBody(request)) as { token?: string };
  } catch {
    send(response, 400, { error: "invalid_request" });
    return;
  }

  if (request.url === "/v1/verify") {
    if (payload.token === invalidToken) {
      send(response, 400, { error: "invalid_token" });
      return;
    }
    send(response, 200, { status: "verified" });
    return;
  }

  if (request.url === "/v1/password/reset") {
    if (payload.token === invalidToken) {
      send(response, 400, { error: "invalid_token" });
      return;
    }
    send(response, 200, { status: "reset" });
    return;
  }

  send(response, 404, { error: "not_found" });
});

server.listen(port, "127.0.0.1");
