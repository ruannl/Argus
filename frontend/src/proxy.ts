import { NextResponse } from "next/server";

import { auth } from "@/auth";
import { goalLoginPath } from "@/lib/goal-return";

export default auth((request) => {
  if (!request.auth?.user) {
    return NextResponse.redirect(
      new URL(goalLoginPath(request.nextUrl.pathname, request.nextUrl.search), request.url),
    );
  }

  return NextResponse.next();
});

export const config = {
  matcher: [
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
