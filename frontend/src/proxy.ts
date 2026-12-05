import { NextResponse } from "next/server";

import { auth } from "@/auth";
import {
  accountTokenCookieName,
  accountTokenCookieOptions,
  accountTokenFlow,
  accountTokenPath,
  encodeAccountTokenCookie,
  takeDeliveredToken,
} from "@/lib/account-token";
import { deliveryIdForToken } from "@/lib/account-token-delivery";
import { goalLoginPath } from "@/lib/goal-return";

export default auth((request) => {
  // Verification and reset links arrive once, in the query string. Move the
  // token into a path-scoped HttpOnly cookie and redirect to the clean URL so
  // the token never becomes part of the rendered page or its router payload.
  const delivered = takeDeliveredToken(request.nextUrl.pathname, request.nextUrl.search);
  if (delivered !== null) {
    const response = NextResponse.redirect(new URL(accountTokenPath(delivered.flow), request.url));
    response.headers.set("Cache-Control", "no-store");
    if (delivered.token !== null) {
      response.cookies.set(
        accountTokenCookieName(delivered.flow),
        encodeAccountTokenCookie(deliveryIdForToken(delivered.token), delivered.token),
        accountTokenCookieOptions(delivered.flow),
      );
    }
    return response;
  }
  // Token pages are public once the proxy has handled any delivery. Do not
  // fall through to the authenticated-workspace redirect below.
  if (accountTokenFlow(request.nextUrl.pathname) !== null) {
    return NextResponse.next();
  }

  if (!request.auth?.user) {
    return NextResponse.redirect(
      new URL(goalLoginPath(request.nextUrl.pathname, request.nextUrl.search), request.url),
    );
  }

  return NextResponse.next();
});

export const config = {
  matcher: [
    "/verify",
    "/reset",
    "/home",
    "/home/:path*",
    "/transactions",
    "/transactions/:path*",
    "/imports",
    "/imports/:path*",
    "/goals",
    "/goals/:path*",
    "/budgets",
    "/budgets/:path*",
    "/settings",
    "/settings/:path*",
    "/admin",
    "/admin/:path*",
  ],
};
