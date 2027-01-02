import Link from "next/link";
import type { CSSProperties } from "react";

import ProductLogo from "@/components/product-logo";
import { PRODUCT_NAME } from "@/lib/brand";
import {
  AUDIENCE_OUTCOME_DETAIL,
  AUDIENCE_OUTCOME_LEAD,
  FEATURE_HIGHLIGHTS,
  formatExampleRand,
  LANDING_EXAMPLE,
  PRIMARY_CTA_LABEL,
  PRODUCT_TAGLINE,
  STATUS_EXAMPLE,
} from "@/lib/landing-content";

export default function Home() {
  const moneyOut = LANDING_EXAMPLE.categories.reduce(
    (total, category) => total + category.value,
    0,
  );
  const net = LANDING_EXAMPLE.moneyIn - moneyOut;
  const largestCategoryValue = Math.max(
    1,
    ...LANDING_EXAMPLE.categories.map((category) => category.value),
  );
  const detailCategory = LANDING_EXAMPLE.categories.find((category) => "transactions" in category);
  const totals = [
    { label: "Money in", value: LANDING_EXAMPLE.moneyIn },
    { label: "Money out", value: moneyOut },
    { label: "Net", value: net },
  ];

  return (
    <main className="landing-page min-h-screen">
      <div className="landing-shell">
        <header className="landing-header">
          <ProductLogo width={144} />
          <nav aria-label="Account" className="landing-account-nav">
            <Link className="landing-text-link" href="/login">
              Log in
            </Link>
            <Link className="argus-primary-action" href="/register">
              {PRIMARY_CTA_LABEL}
            </Link>
          </nav>
        </header>

        <section aria-labelledby="landing-title" className="landing-hero">
          <div className="landing-copy">
            <p className="landing-eyebrow">{PRODUCT_TAGLINE}</p>
            <h1 className="landing-title" id="landing-title">
              {AUDIENCE_OUTCOME_LEAD}
            </h1>
            <p className="landing-description">{AUDIENCE_OUTCOME_DETAIL}</p>
            <p className="landing-manual-note">
              You export and import the statement yourself. {PRODUCT_NAME} does not connect to your
              bank.
            </p>
            <Link className="argus-primary-action landing-hero-action" href="/register">
              {PRIMARY_CTA_LABEL}
            </Link>
          </div>

          <figure
            aria-describedby="landing-example-note"
            className="landing-example"
            data-testid="landing-example"
          >
            <figcaption className="landing-example-caption">
              <div>
                <p className="landing-example-period">
                  Monthly overview · {LANDING_EXAMPLE.currency}
                </p>
                <h2>Example: {LANDING_EXAMPLE.period}</h2>
              </div>
              <span className="landing-example-label">{STATUS_EXAMPLE}</span>
            </figcaption>

            <dl
              aria-label="Invented monthly totals in South African rand"
              className="landing-totals"
            >
              {totals.map((total) => (
                <div key={total.label}>
                  <dt>{total.label}</dt>
                  <dd>{formatExampleRand(total.value)}</dd>
                </div>
              ))}
            </dl>

            <p className="landing-breakdown-label" id="landing-breakdown-label">
              Spending by category · complete
            </p>
            <ul aria-labelledby="landing-breakdown-label" className="landing-category-list">
              {LANDING_EXAMPLE.categories.map((category) => {
                const isDetailCategory = "transactions" in category;
                const barWidth = `${((category.value / largestCategoryValue) * 100).toFixed(1)}%`;

                return (
                  <li
                    className={isDetailCategory ? "landing-category-featured" : undefined}
                    key={category.name}
                  >
                    <span>{category.name}</span>
                    <span aria-hidden="true" className="landing-category-track">
                      <span style={{ "--bar-width": barWidth } as CSSProperties} />
                    </span>
                    <strong>{formatExampleRand(category.value)}</strong>
                  </li>
                );
              })}
            </ul>

            {detailCategory && "transactions" in detailCategory ? (
              <div className="landing-drilldown">
                <h3>
                  {detailCategory.name} · {detailCategory.transactions.length} matching transactions
                </h3>
                <ul className="landing-transaction-list">
                  {detailCategory.transactions.map((transaction) => (
                    <li key={transaction.date}>
                      <span>
                        {transaction.date} · {transaction.description}
                      </span>
                      <strong>{formatExampleRand(transaction.value)}</strong>
                    </li>
                  ))}
                </ul>
              </div>
            ) : null}

            <p className="landing-example-note" id="landing-example-note">
              Net is Money in less Money out. The complete category breakdown totals Money out; the
              grocery transactions shown sum to the Groceries category total.
            </p>
          </figure>
        </section>

        <section aria-labelledby="landing-process-title" className="landing-process">
          <h2 id="landing-process-title">From statement to insight</h2>
          <ol className="landing-process-list">
            {FEATURE_HIGHLIGHTS.map((step, index) => (
              <li key={step.heading}>
                <span aria-hidden="true" className="landing-step-number">
                  0{index + 1}
                </span>
                <div>
                  <h3>{step.heading}</h3>
                  <p>{step.description}</p>
                </div>
              </li>
            ))}
          </ol>
        </section>
      </div>
    </main>
  );
}
