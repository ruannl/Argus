"use client";

import { useEffect } from "react";

export default function RememberPeriod({ name, value }: { name: string; value: string }) {
  useEffect(() => {
    const secure = location.protocol === "https:" ? "; Secure" : "";
    document.cookie = `${name}=${encodeURIComponent(value)}; Path=/home; Max-Age=31536000; SameSite=Lax${secure}`;
  }, [name, value]);
  return null;
}
