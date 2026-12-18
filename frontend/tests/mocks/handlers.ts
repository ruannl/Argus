import { http, HttpResponse, type HttpHandler } from "msw";

// Backend API handlers are added here as backend routes land.
export const handlers: HttpHandler[] = [
  http.get("http://127.0.0.1:3100/api/transactions/health", () =>
    HttpResponse.json({ total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 }),
  ),
];
