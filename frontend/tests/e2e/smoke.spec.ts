import { expect, test } from "@playwright/test";

import { PRODUCT_NAME } from "@/lib/brand";
import {
  AUDIENCE_OUTCOME_DETAIL,
  AUDIENCE_OUTCOME_LEAD,
  FEATURE_HIGHLIGHTS,
  FORBIDDEN_UI_PHRASES,
  HOW_IT_WORKS_STEPS,
  LANDING_EXAMPLE,
  PRIMARY_CTA_LABEL,
  PRODUCT_TAGLINE,
  STATUS_EXAMPLE,
} from "@/lib/landing-content";

function colorChannels(value: string): number[] {
  const rgbMatch = /^rgba?\(([^)]+)\)$/.exec(value.trim());
  if (rgbMatch) {
    return rgbMatch[1]
      .split(/[,\s/]+/)
      .filter(Boolean)
      .slice(0, 3)
      .map(Number);
  }

  const hexMatch = /^#([\da-f]{3}|[\da-f]{6})$/i.exec(value.trim());
  if (!hexMatch) {
    throw new Error(`Expected an RGB or hexadecimal color, received ${value}`);
  }
  const hex = hexMatch[1].length === 3 ? [...hexMatch[1]].map((digit) => digit + digit) : null;
  const channels = hex ?? [
    hexMatch[1].slice(0, 2),
    hexMatch[1].slice(2, 4),
    hexMatch[1].slice(4, 6),
  ];
  return channels.map((channel) => Number.parseInt(channel, 16));
}

function contrastRatio(foreground: string, background: string): number {
  const luminance = (color: string) =>
    colorChannels(color)
      .map((channel) => channel / 255)
      .map((channel) => (channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4))
      .reduce((sum, channel, index) => sum + channel * [0.2126, 0.7152, 0.0722][index], 0);
  const [lighter, darker] = [luminance(foreground), luminance(background)].sort((a, b) => b - a);
  return (lighter + 0.05) / (darker + 0.05);
}

function displayedRand(value: string): number {
  const match = /^([−-])?R([\d,]+)$/.exec(value.trim());
  if (!match) {
    throw new Error(`Expected a displayed whole-rand amount, received ${value}`);
  }
  const magnitude = Number(match[2].replace(/,/g, ""));
  return match[1] ? -magnitude : magnitude;
}

test("security headers are present on every page response", async ({ page }) => {
  const response = await page.goto("/");
  expect(response).not.toBeNull();

  await expect
    .poll(() => response?.headers()["content-security-policy"] ?? "")
    .toContain("default-src 'self'");
  await expect.poll(() => response?.headers()["x-content-type-options"] ?? "").toBe("nosniff");
  await expect.poll(() => response?.headers()["x-frame-options"] ?? "").toBe("DENY");
  await expect
    .poll(() => response?.headers()["referrer-policy"] ?? "")
    .toBe("strict-origin-when-cross-origin");
  await expect
    .poll(() => response?.headers()["strict-transport-security"] ?? "")
    .toContain("max-age=63072000");
});

test("landing page presents the Zargus finance story and tagline", async ({ page }) => {
  await page.goto("/");

  await expect(page).toHaveTitle(PRODUCT_NAME);
  await expect(page.getByRole("img", { name: PRODUCT_NAME })).toBeVisible();
  await expect(page.locator('link[rel="icon"][href="/favicon.svg"]')).toHaveCount(1);
  await expect(page.getByRole("heading", { level: 1, name: AUDIENCE_OUTCOME_LEAD })).toBeVisible();
  await expect(page.getByText(PRODUCT_TAGLINE, { exact: true })).toBeVisible();
  await expect(page.getByText(AUDIENCE_OUTCOME_DETAIL)).toBeVisible();

  for (const content of FEATURE_HIGHLIGHTS) {
    await expect(page.getByRole("heading", { level: 3, name: content.heading })).toBeVisible();
  }

  for (const step of HOW_IT_WORKS_STEPS) {
    await expect(page.getByText(step, { exact: true })).toBeVisible();
  }

  await expect(page.getByText(STATUS_EXAMPLE)).toBeVisible();
  const example = page.getByTestId("landing-example");
  await expect(example.getByRole("heading", { name: "Example: November 2026" })).toBeVisible();
  await expect(example.getByText("Spending by category · complete")).toBeVisible();
  for (const category of LANDING_EXAMPLE.categories) {
    await expect(example.getByText(category.name, { exact: true })).toBeVisible();
  }
  const totalTexts = await example.locator(".landing-totals dd").allTextContents();
  expect(totalTexts).toEqual(["R24,000", "R17,350", "R6,650"]);
  const totals = totalTexts.map(displayedRand);
  expect(totals[0] - totals[1]).toBe(totals[2]);

  const categoryTexts = await example.locator(".landing-category-list strong").allTextContents();
  expect(categoryTexts).toEqual(["R8,900", "R2,480", "R1,650", "R4,320"]);
  const categoryValues = categoryTexts.map(displayedRand);
  expect(categoryValues.reduce((sum, amount) => sum + amount, 0)).toBe(totals[1]);

  const transactionTexts = await example
    .locator(".landing-transaction-list strong")
    .allTextContents();
  expect(transactionTexts).toEqual(["−R1,460", "−R1,020"]);
  const transactionValues = transactionTexts.map(displayedRand);
  expect(Math.abs(transactionValues.reduce((sum, amount) => sum + amount, 0))).toBe(
    categoryValues[1],
  );
  const groceryCategory = LANDING_EXAMPLE.categories.find((category) => "transactions" in category);
  expect(groceryCategory).toBeDefined();
  if (!groceryCategory || !("transactions" in groceryCategory)) {
    throw new Error("The invented grocery category must contain its matching transactions.");
  }
  expect(transactionValues).toEqual(groceryCategory.transactions.map(({ value }) => value));
  const largestCategory = Math.max(...categoryValues);
  const visibleBarWidths = await example
    .locator(".landing-category-track > span")
    .evaluateAll((bars) =>
      bars.map((bar) =>
        Number.parseFloat((bar as HTMLElement).style.getPropertyValue("--bar-width")),
      ),
    );
  expect(visibleBarWidths).toHaveLength(categoryValues.length);
  for (const [index, amount] of categoryValues.entries()) {
    expect(visibleBarWidths[index]).toBeCloseTo((amount / largestCategory) * 100, 1);
  }
  await expect(page.getByText(/Zargus does not connect to your bank/)).toBeVisible();

  const cta = page.locator(".landing-copy").getByRole("link", { name: PRIMARY_CTA_LABEL });
  await expect(cta).toHaveAttribute("href", "/register");
  await expect(cta).toBeVisible();

  await expect(page.locator('meta[name="description"]')).toHaveAttribute(
    "content",
    /See where your money goes/,
  );
});

test("the invented financial example is confined to the homepage", async ({ page }) => {
  for (const route of [
    "/login",
    "/register",
    "/forgot-password",
    "/verify",
    "/reset",
    "/home",
    "/transactions",
    "/imports",
    "/goals",
    "/budgets",
    "/settings",
    "/admin",
  ]) {
    await page.goto(route);
    await expect(page.getByTestId("landing-example")).toHaveCount(0);
    await expect(page.locator("body")).not.toContainText("R24,000");
    await expect(page.locator("body")).not.toContainText("Invented example");
    await expect(page.locator("body")).not.toContainText(AUDIENCE_OUTCOME_DETAIL);
  }
});

test("the landing header links to login and register", async ({ page }) => {
  await page.goto("/");

  const accountNav = page.getByRole("navigation", { name: "Account" });
  await expect(accountNav.getByRole("link", { name: "Log in" })).toHaveAttribute("href", "/login");
  await expect(accountNav.getByRole("link", { name: "Create an account" })).toHaveAttribute(
    "href",
    "/register",
  );

  await accountNav.getByRole("link", { name: "Log in" }).click();
  await expect(page).toHaveURL(/\/login$/);
});

test("the primary action opens the registration page", async ({ page }) => {
  await page.goto("/");
  await page.locator(".landing-copy").getByRole("link", { name: PRIMARY_CTA_LABEL }).click();

  await expect(page).toHaveURL(/\/register$/);
  await expect(page.getByRole("heading", { level: 1, name: "Create an account" })).toBeVisible();
});

test("the retired sample page returns 404", async ({ page }) => {
  const response = await page.goto("/sample-page");

  expect(response?.status()).toBe(404);
  await expect(page.locator("body")).not.toContainText("A sample content page");
});

test("the login page shows email, password, and submit controls", async ({ page }) => {
  await page.goto("/login");

  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await expect(page.getByLabel("Email")).toBeVisible();
  await expect(page.getByLabel("Password")).toBeVisible();
  await expect(page.getByRole("button", { name: "Sign in" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Forgot password?" })).toHaveAttribute(
    "href",
    "/forgot-password",
  );
});

test("the forgot-password page shows the email request form", async ({ page }) => {
  await page.goto("/forgot-password");

  await expect(
    page.getByRole("heading", { level: 1, name: "Forgot your password?" }),
  ).toBeVisible();
  await expect(page.getByLabel("Email")).toBeVisible();
  await expect(page.getByRole("button", { name: "Request password reset" })).toBeVisible();
});

test("reset without a token shows the invalid-link copy", async ({ page }) => {
  await page.goto("/reset");

  await expect(page.getByText("This reset link is invalid or has expired.")).toBeVisible();
  await expect(page.getByLabel("New password")).not.toBeVisible();
});

test("reset with a well-formed token moves it out of the rendered page", async ({ page }) => {
  const token = "b".repeat(64);
  const delivery = await page.request.get(`/reset?token=${token}`, { maxRedirects: 0 });
  expect(delivery.status()).toBe(307);
  const landing = new URL(delivery.headers()["location"], delivery.url());
  expect(landing.pathname).toBe("/reset");
  expect(/^\?delivery=[0-9a-f]{32}$/.test(landing.search)).toBe(true);
  expect(landing.href).not.toContain(token);
  expect(await delivery.text()).not.toContain(token);

  await page.goto(`/reset?token=${token}`);
  await expect(page).toHaveURL(landing.href);
  expect(await page.content()).not.toContain(token);
  await expect(page.getByLabel("New password")).toBeVisible();
  await expect(page.getByRole("button", { name: "Reset password" })).toBeVisible();
});

test("reset rejects a stale form after another link replaces the cookie", async ({ page }) => {
  const tokenA = "d".repeat(64);
  const tokenB = "e".repeat(64);
  const context = page.context();
  const first = await context.newPage();
  const second = await context.newPage();

  await first.goto(`/reset?token=${tokenA}`);
  await expect(first.getByLabel("New password")).toBeVisible();
  await second.goto(`/reset?token=${tokenB}`);
  await expect(second.getByLabel("New password")).toBeVisible();

  await first.getByLabel("New password").fill("stale-form-password");
  await first.getByRole("button", { name: "Reset password" }).click();
  await expect(
    first.getByText("This form no longer matches the link in this browser. Open the link again."),
  ).toBeVisible();

  const cookies = await context.cookies();
  const resetCookie = cookies.find((cookie) => cookie.name === "argus-reset-token");
  expect(resetCookie?.value.endsWith(tokenB)).toBe(true);

  await first.close();
  await second.close();
});

test("reset shows and focuses the success result after the cookie clears", async ({ page }) => {
  await page.goto(`/reset?token=${"c".repeat(64)}`);
  await page.getByLabel("New password").fill("a compliant password");
  await page.getByLabel("New password").press("Enter");

  const status = page.getByRole("status");
  await expect(status).toHaveText("Your password has been reset. You can sign in.");
  await expect(status).toBeFocused();

  const cookies = await page.context().cookies();
  expect(cookies.some((cookie) => cookie.name === "argus-reset-token")).toBe(false);
});

test("reset shows and focuses the invalid-link result after expiry", async ({ page }) => {
  await page.goto(`/reset?token=${"e".repeat(64)}`);
  await page.getByLabel("New password").fill("a compliant password");
  await page.getByLabel("New password").press("Enter");

  const alert = page
    .getByRole("alert")
    .filter({ hasText: "This reset link is invalid or has expired." });
  await expect(alert).toBeVisible();
  await expect(alert).toBeFocused();

  const cookies = await page.context().cookies();
  expect(cookies.some((cookie) => cookie.name === "argus-reset-token")).toBe(false);
});

test("unauthenticated workspace routes end on the login page", async ({ page }) => {
  for (const route of [
    "/home",
    "/transactions",
    "/transactions/missing",
    "/imports",
    "/imports/review/missing",
    "/imports/missing",
    "/goals",
    "/goals/missing",
    "/settings",
    "/admin",
  ]) {
    await page.goto(route);
    await expect(page).toHaveURL(/\/login(\?returnTo=.*)?$/);
    await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  }
});

test("an absent-session goals visit preserves only the validated return link", async ({ page }) => {
  await page.goto("/goals?status=archived");
  await expect(page).toHaveURL(/\/login\?returnTo=%2Fgoals%3Fstatus%3Darchived$/);

  await page.goto("/goals?name=private");
  await expect(page).toHaveURL(/\/login$/);
});

test("the register page shows the customer form", async ({ page }) => {
  await page.goto("/register");

  await expect(page.getByRole("heading", { level: 1, name: "Create an account" })).toBeVisible();
  await expect(page.getByLabel("Email")).toBeVisible();
  await expect(page.getByLabel("Password")).not.toBeVisible();
  await expect(page.getByRole("button", { name: "Create account" })).toBeVisible();
});

test("verify without a token shows the invalid-link copy", async ({ page }) => {
  await page.goto("/verify");

  await expect(page.getByText("This verification link is invalid or has expired.")).toBeVisible();
  await expect(page.getByLabel("New password")).not.toBeVisible();
});

test("verify with a well-formed token moves it out of the rendered page", async ({ page }) => {
  const token = "c".repeat(64);
  const delivery = await page.request.get(`/verify?token=${token}`, { maxRedirects: 0 });
  expect(delivery.status()).toBe(307);
  const landing = new URL(delivery.headers()["location"], delivery.url());
  expect(landing.pathname).toBe("/verify");
  expect(/^\?delivery=[0-9a-f]{32}$/.test(landing.search)).toBe(true);
  expect(landing.href).not.toContain(token);
  expect(await delivery.text()).not.toContain(token);

  await page.goto(`/verify?token=${token}`);
  await expect(page).toHaveURL(landing.href);
  expect(await page.content()).not.toContain(token);
  await expect(page.getByLabel("New password")).toBeVisible();
  await expect(page.getByRole("button", { name: "Set password and verify email" })).toBeVisible();
});

test("verify strips a malformed token before rendering", async ({ page }) => {
  await page.goto("/verify?token=not-a-real-token");

  await expect(page).toHaveURL(/\/verify$/);
  await expect(page.getByText("This verification link is invalid or has expired.")).toBeVisible();
});

test("verify rejects a stale form after another link replaces the cookie", async ({ page }) => {
  const tokenA = "d".repeat(64);
  const tokenB = "e".repeat(64);
  const context = page.context();
  const first = await context.newPage();
  const second = await context.newPage();

  await first.goto(`/verify?token=${tokenA}`);
  await expect(first.getByLabel("New password")).toBeVisible();
  await second.goto(`/verify?token=${tokenB}`);
  await expect(second.getByLabel("New password")).toBeVisible();

  await first.getByLabel("New password").fill("stale-form-password");
  await first.getByRole("button", { name: "Set password and verify email" }).click();
  await expect(
    first.getByText("This form no longer matches the link in this browser. Open the link again."),
  ).toBeVisible();

  const cookies = await context.cookies();
  const verifyCookie = cookies.find((cookie) => cookie.name === "argus-verify-token");
  expect(verifyCookie?.value.endsWith(tokenB)).toBe(true);

  await first.close();
  await second.close();
});

test("verify shows and focuses the success result after the cookie clears", async ({ page }) => {
  await page.goto(`/verify?token=${"c".repeat(64)}`);
  await page.getByLabel("New password").fill("a compliant password");
  await page.getByLabel("New password").press("Enter");

  const status = page.getByRole("status");
  await expect(status).toHaveText("Your email is verified. You can sign in.");
  await expect(status).toBeFocused();

  const cookies = await page.context().cookies();
  expect(cookies.some((cookie) => cookie.name === "argus-verify-token")).toBe(false);
});

test("verify shows and focuses the invalid-link result after expiry", async ({ page }) => {
  await page.goto(`/verify?token=${"e".repeat(64)}`);
  await page.getByLabel("New password").fill("a compliant password");
  await page.getByLabel("New password").press("Enter");

  const alert = page
    .getByRole("alert")
    .filter({ hasText: "This verification link is invalid or has expired." });
  await expect(alert).toBeVisible();
  await expect(alert).toBeFocused();

  const cookies = await page.context().cookies();
  expect(cookies.some((cookie) => cookie.name === "argus-verify-token")).toBe(false);
});

test("forbidden phrases are absent from the landing page", async ({ page }) => {
  await page.goto("/");
  const renderedText = await page.locator("body").innerText();

  for (const phrase of FORBIDDEN_UI_PHRASES) {
    expect(renderedText).not.toContain(phrase);
  }
});

test("the CTA remains usable at narrow and wide viewports", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 800 });
  await page.goto("/");
  const cta = page.locator(".landing-copy").getByRole("link", { name: PRIMARY_CTA_LABEL });
  await expect(cta).toBeVisible();
  await expect(cta).toBeEnabled();

  await page.setViewportSize({ width: 1280, height: 800 });
  await expect(cta).toBeVisible();
  await expect(cta).toBeEnabled();
});

test("keyboard focus and Enter activate the CTA at 1280px", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  const cta = page.locator(".landing-copy").getByRole("link", { name: PRIMARY_CTA_LABEL });
  for (let index = 0; index < 10; index += 1) {
    await page.keyboard.press("Tab");
    if (await cta.evaluate((element) => element === document.activeElement)) {
      break;
    }
  }
  await expect(cta).toBeFocused();
  await page.keyboard.press("Enter");

  await expect(page).toHaveURL(/\/register$/);
});

test("the theme defaults to dark and the toggle persists light", async ({ page }) => {
  await page.goto("/");

  const html = page.locator("html");
  await expect(html).toHaveClass(/dark/);

  await page.getByRole("button", { name: "Switch between light and dark theme" }).click();
  await expect(html).not.toHaveClass(/dark/);
  await expect
    .poll(() => page.evaluate(() => document.documentElement.style.colorScheme))
    .toBe("light");

  await page.reload();
  await expect(html).not.toHaveClass(/dark/);
});

test("public pages do not request the finance workspace font", async ({ page }) => {
  const fontRequests: string[] = [];
  page.on("request", (request) => {
    if (/\.woff2($|\?)/.test(request.url())) {
      fontRequests.push(request.url());
    }
  });

  await page.goto("/login");
  await page.waitForLoadState("networkidle");

  expect(fontRequests).toEqual([]);
});

for (const theme of ["light", "dark"] as const) {
  for (const width of [320, 375, 1440] as const) {
    test(`${theme} ${width}px: homepage and account routes retain readable content`, async ({
      page,
    }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.addInitScript((selectedTheme) => {
        localStorage.setItem("argus-theme", selectedTheme);
      }, theme);
      await page.goto("/");

      const html = page.locator("html");
      if (theme === "dark") {
        await expect(html).toHaveClass(/\bdark\b/);
      } else {
        await expect(html).not.toHaveClass(/\bdark\b/);
      }

      await expect(
        page.getByRole("heading", { level: 1, name: AUDIENCE_OUTCOME_LEAD }),
      ).toBeVisible();
      await expect(page.getByTestId("landing-example")).toBeVisible();
      await expect(page.getByText(STATUS_EXAMPLE, { exact: true })).toBeVisible();
      const homepageLayout = await page.evaluate(() => ({
        documentWidth: document.documentElement.scrollWidth,
        viewportWidth: window.innerWidth,
        heroColumns: getComputedStyle(document.querySelector(".landing-hero")!)
          .gridTemplateColumns.trim()
          .split(/\s+/).length,
      }));
      expect(homepageLayout.documentWidth).toBeLessThanOrEqual(homepageLayout.viewportWidth);
      expect(homepageLayout.heroColumns).toBe(width <= 864 ? 1 : 2);

      const primary = page.locator(".landing-copy .argus-primary-action");
      const primaryColors = await primary.evaluate((element) => {
        const style = getComputedStyle(element);
        return {
          background: style.backgroundColor,
          border: style.borderColor,
          foreground: style.color,
        };
      });
      expect(primaryColors.background).toBe(
        theme === "light" ? "rgb(37, 99, 216)" : "rgb(154, 194, 255)",
      );
      expect(primaryColors.foreground).toBe(
        theme === "light" ? "rgb(255, 255, 255)" : "rgb(11, 33, 69)",
      );
      expect(
        contrastRatio(primaryColors.foreground, primaryColors.background),
      ).toBeGreaterThanOrEqual(4.5);
      expect(contrastRatio(primaryColors.border, primaryColors.background)).toBeGreaterThanOrEqual(
        3,
      );
      const statusColors = await page.locator(".landing-example-label").evaluate((element) => {
        const style = getComputedStyle(element);
        return { background: style.backgroundColor, foreground: style.color };
      });
      expect(
        contrastRatio(statusColors.foreground, statusColors.background),
      ).toBeGreaterThanOrEqual(4.5);

      for (const [route, buttonName, fieldName] of [
        ["/login", "Sign in", "Email"],
        ["/register", "Create account", "Email"],
        ["/forgot-password", "Request password reset", "Email"],
        [`/reset?token=${"a".repeat(64)}`, "Reset password", "New password"],
        [`/verify?token=${"b".repeat(64)}`, "Set password and verify email", "New password"],
      ] as const) {
        await page.goto(route);
        await expect(page.getByLabel(fieldName, { exact: true })).toBeVisible();
        const button = page.getByRole("button", { name: buttonName, exact: true });
        await expect(button).toBeVisible();
        const buttonColors = await button.evaluate((element) => {
          const style = getComputedStyle(element);
          return {
            background: style.backgroundColor,
            border: style.borderColor,
            foreground: style.color,
          };
        });
        expect(buttonColors.background).toBe(
          theme === "light" ? "rgb(37, 99, 216)" : "rgb(154, 194, 255)",
        );
        expect(buttonColors.foreground).toBe(
          theme === "light" ? "rgb(255, 255, 255)" : "rgb(11, 33, 69)",
        );
        expect(
          contrastRatio(buttonColors.foreground, buttonColors.background),
        ).toBeGreaterThanOrEqual(4.5);
        expect(contrastRatio(buttonColors.border, buttonColors.background)).toBeGreaterThanOrEqual(
          3,
        );
        const input = page.getByLabel(fieldName, { exact: true });
        const inputColors = await input.evaluate((element) => {
          const label = (element as HTMLInputElement).labels?.[0];
          const card = element.closest(".account-card");
          if (!label || !card) {
            throw new Error("Account form input needs a visible label inside its task card.");
          }
          const inputStyle = getComputedStyle(element);
          const labelStyle = getComputedStyle(label);
          return {
            background: inputStyle.backgroundColor,
            border: inputStyle.borderColor,
            foreground: inputStyle.color,
            labelForeground: labelStyle.color,
            surface: getComputedStyle(card).backgroundColor,
          };
        });
        expect(contrastRatio(inputColors.border, inputColors.background)).toBeGreaterThanOrEqual(3);
        expect(
          contrastRatio(inputColors.foreground, inputColors.background),
        ).toBeGreaterThanOrEqual(4.5);
        expect(
          contrastRatio(inputColors.labelForeground, inputColors.surface),
        ).toBeGreaterThanOrEqual(4.5);
        const layout = await page.evaluate(() => ({
          documentWidth: document.documentElement.scrollWidth,
          viewportWidth: window.innerWidth,
        }));
        expect(layout.documentWidth).toBeLessThanOrEqual(layout.viewportWidth);
        const card = await page.locator(".account-card").boundingBox();
        expect(card).not.toBeNull();
        if (card) {
          expect(Math.abs(card.x + card.width / 2 - width / 2)).toBeLessThanOrEqual(1);
        }
      }
    });
  }
}

for (const theme of ["light", "dark"] as const) {
  test(`${theme}: keyboard focus is visible on the public homepage and account form`, async ({
    page,
  }) => {
    await page.addInitScript((selectedTheme) => {
      localStorage.setItem("argus-theme", selectedTheme);
    }, theme);
    await page.goto("/");
    const loginLink = page.getByRole("navigation", { name: "Account" }).getByRole("link", {
      name: "Log in",
    });
    await page.keyboard.press("Tab");
    await expect(loginLink).toBeFocused();
    const linkFocus = await loginLink.evaluate((element) => {
      const style = getComputedStyle(element);
      const pageSurface = getComputedStyle(document.querySelector(".landing-page")!)
        .getPropertyValue("--landing-page")
        .trim();
      return {
        outlineColor: style.outlineColor,
        outlineStyle: style.outlineStyle,
        outlineWidth: style.outlineWidth,
        pageSurface,
      };
    });
    expect(linkFocus.outlineStyle).toBe("solid");
    expect(linkFocus.outlineWidth).toBe("3px");
    expect(linkFocus.outlineColor).toBe(
      theme === "light" ? "rgb(26, 86, 176)" : "rgb(154, 194, 255)",
    );
    expect(contrastRatio(linkFocus.outlineColor, linkFocus.pageSurface)).toBeGreaterThanOrEqual(3);

    await page.goto("/login");
    const backLink = page.getByRole("link", { name: `Back to ${PRODUCT_NAME}` });
    await page.keyboard.press("Tab");
    await expect(backLink).toBeFocused();
    await page.keyboard.press("Tab");
    const email = page.getByLabel("Email", { exact: true });
    await expect(email).toBeFocused();
    const inputFocus = await email.evaluate((element) => {
      const style = getComputedStyle(element);
      const card = element.closest(".account-card");
      if (!card) {
        throw new Error("The focused account input must remain inside its task card.");
      }
      return {
        outlineColor: style.outlineColor,
        outlineStyle: style.outlineStyle,
        outlineWidth: style.outlineWidth,
        surface: getComputedStyle(card).backgroundColor,
      };
    });
    expect(inputFocus.outlineStyle).toBe("solid");
    expect(inputFocus.outlineWidth).toBe("3px");
    expect(inputFocus.outlineColor).toBe(
      theme === "light" ? "rgb(26, 86, 176)" : "rgb(154, 194, 255)",
    );
    expect(contrastRatio(inputFocus.outlineColor, inputFocus.surface)).toBeGreaterThanOrEqual(3);
  });
}
