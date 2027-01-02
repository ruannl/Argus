import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

const push = vi.fn();
const refresh = vi.fn();

vi.mock("next/navigation", () => ({
  useRouter: () => ({ push, refresh }),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  createAccountAction: vi.fn(),
}));

import ImportWorkspace from "@/app/imports/import-workspace";

const account = {
  id: "financial-account-id",
  display_name: "Cheque",
  institution: null,
  currency: "ZAR",
  is_archived: false,
  transaction_count: 0,
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

const fnbAccount = { ...account, institution: "FNB" };

const standardBankAccount = {
  ...account,
  id: "standardbank-account-id",
  institution: "Standardbank",
};

function inspectResult(headerLine: string) {
  return {
    detected_source_kind: "generic_csv",
    limits: {
      max_file_bytes: 10_000_000,
      max_data_rows: 20_000,
      max_pdf_pages: 200,
      max_description_scalars: 4096,
    },
    proposed_start_date: "2025-01-01",
    proposed_end_date: "2025-01-31",
    mapping: {
      header_line: headerLine,
      delimiter: ",",
      date_format: "yyyy-MM-dd",
      decimal_separator: ".",
      thousands_separator: "none",
      amount_mode: "signed",
      date_column: "0",
      description_column: "1",
      amount_column: "2",
      direction: "normal",
      negative_style: "parentheses",
    },
    required_confirmations: [],
    warnings: [],
    preview: [],
    preview_truncated: false,
    can_prepare: true,
    previous_imports: [],
  };
}

function jsonResponse(value: unknown) {
  return Promise.resolve(
    new Response(JSON.stringify(value), {
      status: 200,
      headers: { "content-type": "application/json" },
    }),
  );
}

describe("import workspace", () => {
  beforeEach(() => {
    push.mockReset();
    refresh.mockReset();
    vi.restoreAllMocks();
  });

  it("requires reinspection after a mapping change and preserves the confirmed negative style", async () => {
    const inspectBodies: Record<string, unknown>[] = [];
    const prepareBodies: Record<string, unknown>[] = [];
    let inspectCount = 0;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        const options = JSON.parse(String((init?.body as FormData).get("options"))) as Record<
          string,
          unknown
        >;
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        if (mode === "prepare") {
          prepareBodies.push(options);
          return jsonResponse({ summary: { id: "review-id" }, page: { rows: [] } });
        }
        inspectBodies.push(options);
        inspectCount += 1;
        return jsonResponse(inspectResult(inspectCount === 1 ? "1" : "2"));
      }),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    const fileInput = container.querySelector('input[type="file"]');
    expect(fileInput).not.toBeNull();
    fireEvent.change(fileInput as HTMLInputElement, {
      target: {
        files: [
          new File(["Date,Description,Amount\n2025-01-02,Shop,-10.00\n"], "statement.csv", {
            type: "text/csv",
          }),
        ],
      },
    });

    await user.selectOptions(screen.getByLabelText("Statement format"), "generic_csv");
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => {
      expect(
        screen.getByText("Inspection complete. Confirm the mapping and statement dates."),
      ).toBeInTheDocument();
    });
    expect(screen.queryByLabelText(/South African rand/)).not.toBeInTheDocument();
    expect(
      screen.getByText("This workspace accepts ZAR statements only.", { exact: false }),
    ).toBeInTheDocument();

    const headerLine = screen.getByLabelText("Header line");
    await user.clear(headerLine);
    await user.type(headerLine, "2");

    expect(
      screen.getByText("Mapping changed. Inspect again to refresh the preview before preparing."),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Prepare review" })).toBeDisabled();
    expect(prepareBodies).toHaveLength(0);

    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => {
      expect(screen.getByLabelText("Header line")).toHaveValue("2");
    });
    await user.click(screen.getByRole("button", { name: "Prepare review" }));

    await waitFor(() => expect(push).toHaveBeenCalledWith("/imports/review/review-id"));
    expect(prepareBodies).toHaveLength(1);
    expect(prepareBodies[0].confirm_zar).toBe(true);
    const config = prepareBodies[0].parser_config as Record<string, unknown>;
    expect(config.header_line).toBe(2);
    expect(config.negative_style).toBe("parentheses");
    expect(inspectBodies).toHaveLength(2);
    expect(inspectBodies.every((body) => body.confirm_zar === true)).toBe(true);
  });

  it("offers PDF import and selects the PDF format for a chosen PDF", () => {
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    const format = screen.getByLabelText("Statement format") as HTMLSelectElement;
    expect(Array.from(format.options).map((option) => option.textContent)).toEqual([
      "FNB CSV or ZIP",
      "Standard Bank PDF",
      "FNB Private Wealth Credit Card PDF",
      "FNB Fusion Private Wealth Cheque PDF",
      "Generic CSV with mapping",
    ]);
    expect(format.value).toBe("generic_csv");

    const fileInput = container.querySelector('input[type="file"]') as HTMLInputElement;
    expect(fileInput.accept).toContain(".pdf");
    fireEvent.change(fileInput, {
      target: {
        files: [new File(["%PDF-1.7"], "statement.pdf", { type: "application/pdf" })],
      },
    });

    expect(format.value).toBe("standard_bank_pdf");
    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.getByText("statement.pdf")).toBeInTheDocument();
    expect(screen.getByText(/PDF statement/)).toBeInTheDocument();
  });

  it("shows the selected filename transiently and uploads only the generated name", async () => {
    const uploads: FormData[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        expect(url).toBe("/imports/upload?mode=inspect");
        uploads.push(init?.body as FormData);
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
        });
      }),
    );
    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    const fileInput = container.querySelector('input[type="file"]') as HTMLInputElement;
    fireEvent.change(fileInput, {
      target: {
        files: [
          new File(["%PDF-1.7"], "synthetic-account-statement.pdf", {
            type: "application/pdf",
          }),
        ],
      },
    });

    expect(screen.getByText("synthetic-account-statement.pdf")).toBeInTheDocument();
    expect(
      screen.getByText(
        /sent with inspect and prepare requests and is retained with a prepared review/,
      ),
    ).toBeInTheDocument();
    expect(screen.getByText(/never written to logs/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(uploads).toHaveLength(1));
    const uploaded = uploads[0].get("file") as File;
    expect(uploaded.name).toBe("statement.bin");
    const options = JSON.parse(String(uploads[0].get("options"))) as Record<string, unknown>;
    expect(options.source_filename).toBe("synthetic-account-statement.pdf");
  });

  it("sends the PDF century and requires reinspection after it changes", async () => {
    const inspectBodies: Record<string, unknown>[] = [];
    const prepareBodies: Record<string, unknown>[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        const body = JSON.parse(String((init?.body as FormData).get("options"))) as Record<
          string,
          unknown
        >;
        if (mode === "prepare") {
          prepareBodies.push(body);
          return jsonResponse({ summary: { id: "review-id" }, page: { rows: [] } });
        }
        expect(mode).toBe("inspect");
        inspectBodies.push(body);
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
        });
      }),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );
    await user.selectOptions(screen.getByLabelText("Statement format"), "standard_bank_pdf");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.7"], "statement.pdf", { type: "application/pdf" })],
      },
    });

    const centuryInput = screen.getByLabelText("Two-digit-year century");
    expect(centuryInput).toHaveValue("2000");
    await user.clear(centuryInput);
    await user.type(centuryInput, "1900");
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(inspectBodies).toHaveLength(1));
    expect(inspectBodies[0].parser_config).toEqual({ format: "standard_bank", century: 1900 });
    expect(
      screen.getByText("Inspection complete. Confirm the mapping and statement dates."),
    ).toBeInTheDocument();

    await user.clear(screen.getByLabelText("Two-digit-year century"));
    expect(
      screen.queryByText("Inspection complete. Confirm the mapping and statement dates."),
    ).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Prepare review" })).toBeNull();

    await user.type(screen.getByLabelText("Two-digit-year century"), "2000");
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(inspectBodies).toHaveLength(2));
    await user.click(screen.getByRole("button", { name: "Prepare review" }));
    await waitFor(() => expect(push).toHaveBeenCalledWith("/imports/review/review-id"));
    expect(prepareBodies).toHaveLength(1);
    expect(prepareBodies[0].parser_config).toEqual({ format: "standard_bank", century: 2000 });
  });

  it("explains unresolved preview dates instead of showing a bare date placeholder", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () =>
        jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
          preview: [
            {
              row_id: "row-1",
              source_line: 1,
              source_page: 1,
              source_row_number: 1,
              raw_values: {},
              transaction_date: null,
              description: "Synthetic unresolved row",
              amount: "-10.00",
              validation_codes: [],
              warnings: ["century_required"],
            },
          ],
          preview_truncated: false,
        }),
      ),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );
    await user.selectOptions(screen.getByLabelText("Statement format"), "standard_bank_pdf");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.7"], "statement.pdf", { type: "application/pdf" })],
      },
    });

    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(screen.getByText("Date unresolved")).toBeInTheDocument());
    expect(
      screen.getByText("Some dates use two-digit years and could not be resolved.", {
        exact: false,
      }),
    ).toBeInTheDocument();
    expect(screen.queryByText("date?")).not.toBeInTheDocument();
  });

  it("warns before importing a Standard Bank statement into an FNB account", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string) => {
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        if (mode === "prepare") {
          return jsonResponse({ summary: { id: "review-id" }, page: { rows: [] } });
        }
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
        });
      }),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[fnbAccount, standardBankAccount]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    expect(screen.getByRole("option", { name: "Cheque — FNB" })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: "Cheque — Standardbank" })).toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText("Statement format"), "standard_bank_pdf");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.7"], "statement.pdf", { type: "application/pdf" })],
      },
    });
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));

    const warning = await screen.findByRole("alert");
    expect(warning).toHaveTextContent("Standard Bank PDF");
    expect(warning).toHaveTextContent("set to FNB");
    expect(screen.getByRole("button", { name: "Prepare review" })).toBeDisabled();

    await user.click(
      screen.getByRole("checkbox", {
        name: "Import this statement into this account anyway.",
      }),
    );

    expect(screen.getByRole("button", { name: "Prepare review" })).toBeEnabled();
  });

  it("does not warn when the statement bank matches the account institution", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () =>
        jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
        }),
      ),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[standardBankAccount]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    await user.selectOptions(screen.getByLabelText("Statement format"), "standard_bank_pdf");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.7"], "statement.pdf", { type: "application/pdf" })],
      },
    });
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));

    expect(await screen.findByText("Detected Standard Bank PDF")).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Prepare review" })).toBeEnabled();
  });

  it("shows the last committed coverage for the inspected account and format", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () =>
        jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "fnb_csv",
          previous_imports: [
            {
              id: "previous-2",
              source_type: "fnb_zip",
              start_date: "2024-01-05",
              end_date: "2024-02-05",
              source_filename: "fnb-statement-feb.zip",
              created_at: "2024-02-06T09:30:00.0000000Z",
            },
            {
              id: "previous-1",
              source_type: "fnb_csv",
              start_date: "2024-01-01",
              end_date: "2024-01-31",
              source_filename: "fnb-statement-jan.csv",
              created_at: "2024-02-01T09:30:00.0000000Z",
            },
          ],
        }),
      ),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [
          new File(["Date,Description,Amount\n2025-01-02,Shop,-10.00\n"], "statement.csv", {
            type: "text/csv",
          }),
        ],
      },
    });
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));

    await waitFor(() => {
      expect(
        screen.getByRole("heading", { name: "Previous imports for this account and format" }),
      ).toBeInTheDocument();
    });
    expect(screen.getByText("2024-01-05 to 2024-02-05")).toBeInTheDocument();
    expect(screen.getByText("2024-01-01 to 2024-01-31")).toBeInTheDocument();
    expect(screen.getByText("Imported 2024-02-06 · FNB CSV or ZIP")).toBeInTheDocument();
    expect(screen.getByText("fnb-statement-feb.zip")).toBeInTheDocument();
    expect(screen.getByText("fnb-statement-jan.csv")).toBeInTheDocument();
    expect(
      screen.queryByText("No previous imports for this account and format."),
    ).not.toBeInTheDocument();
  });

  it("sends the FNB credit-card PDF preset and keeps it when a PDF is chosen", async () => {
    const inspectBodies: Record<string, unknown>[] = [];
    const prepareBodies: Record<string, unknown>[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        const options = JSON.parse(String((init?.body as FormData).get("options"))) as Record<
          string,
          unknown
        >;
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        if (mode === "prepare") {
          prepareBodies.push(options);
          return jsonResponse({ summary: { id: "review-id" }, page: { rows: [] } });
        }
        inspectBodies.push(options);
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "fnb_credit_card_pdf",
          proposed_start_date: null,
          proposed_end_date: null,
          earliest_transaction_date: "2026-04-06",
          latest_transaction_date: "2026-05-06",
          preview: [
            {
              row_id: "preview-row",
              source_line: 1,
              source_page: 2,
              source_row_number: 1,
              raw_values: {},
              transaction_date: "2026-04-06",
              description: "No description",
              amount: "-19.90",
              validation_codes: [],
              warnings: ["description_unavailable", "date_before_coverage"],
            },
          ],
        });
      }),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    const format = screen.getByLabelText("Statement format") as HTMLSelectElement;
    await user.selectOptions(format, "fnb_credit_card_pdf");
    const fileInput = container.querySelector('input[type="file"]') as HTMLInputElement;
    fireEvent.change(fileInput, {
      target: {
        files: [new File(["%PDF-1.3"], "statement.pdf", { type: "application/pdf" })],
      },
    });
    expect(format.value).toBe("fnb_credit_card_pdf");
    expect(screen.queryByLabelText("Two-digit-year century")).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(inspectBodies).toHaveLength(1));
    expect(inspectBodies[0].source_kind).toBe("fnb_credit_card_pdf");
    expect(inspectBodies[0].parser_config).toEqual({ format: "fnb_credit_card" });
    expect(
      screen.getByText(/Credit-card transactions dated before the start keep their printed date/),
    ).toBeInTheDocument();
    expect(screen.getByText("description_unavailable, date_before_coverage")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Prepare review" })).toBeDisabled();
    expect(
      screen.getByText("Enter the statement start and end dates before preparing the review."),
    ).toBeInTheDocument();

    expect(
      screen.getByText(/Extracted transaction dates span 2026-04-06 to 2026-05-06/),
    ).toBeInTheDocument();
    expect(screen.getByText(/not proposed as statement coverage/)).toBeInTheDocument();
    expect(screen.getByLabelText("Statement start date")).toHaveValue("");
    expect(screen.getByLabelText("Statement end date")).toHaveValue("");

    fireEvent.change(screen.getByLabelText("Statement start date"), {
      target: { value: "2026-02-09" },
    });
    fireEvent.change(screen.getByLabelText("Statement end date"), {
      target: { value: "2026-03-09" },
    });
    expect(screen.getByRole("button", { name: "Prepare review" })).toBeEnabled();
    await user.click(screen.getByRole("button", { name: "Prepare review" }));
    await waitFor(() => expect(push).toHaveBeenCalledWith("/imports/review/review-id"));
    expect(prepareBodies).toHaveLength(1);
    expect(prepareBodies[0].source_kind).toBe("fnb_credit_card_pdf");
    expect(prepareBodies[0].start_date).toBe("2026-02-09");
    expect(prepareBodies[0].end_date).toBe("2026-03-09");
  });

  it("sends the FNB cheque PDF preset and keeps it when a PDF is chosen", async () => {
    const inspectBodies: Record<string, unknown>[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (_url: string, init?: RequestInit) => {
        const options = JSON.parse(String((init?.body as FormData).get("options"))) as Record<
          string,
          unknown
        >;
        inspectBodies.push(options);
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "fnb_cheque_pdf",
          proposed_start_date: "2025-12-11",
          proposed_end_date: "2026-01-10",
          preview: [
            {
              row_id: "preview-row",
              source_line: 1,
              source_page: 1,
              source_row_number: 1,
              raw_values: {},
              transaction_date: "2025-12-15",
              description: "No description",
              amount: "-69.00",
              validation_codes: [],
              warnings: ["description_unavailable"],
            },
          ],
        });
      }),
    );

    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    const format = screen.getByLabelText("Statement format") as HTMLSelectElement;
    await user.selectOptions(format, "fnb_cheque_pdf");
    const fileInput = container.querySelector('input[type="file"]') as HTMLInputElement;
    fireEvent.change(fileInput, {
      target: {
        files: [new File(["%PDF-1.4"], "statement.pdf", { type: "application/pdf" })],
      },
    });
    expect(format.value).toBe("fnb_cheque_pdf");
    expect(screen.queryByLabelText("Two-digit-year century")).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(inspectBodies).toHaveLength(1));
    expect(inspectBodies[0].source_kind).toBe("fnb_cheque_pdf");
    expect(inspectBodies[0].parser_config).toEqual({ format: "fnb_cheque" });
    expect(
      screen.getByText(/Rows outside the coverage period stay invalid until you adjust the dates/),
    ).toBeInTheDocument();
    expect(screen.getByText("description_unavailable")).toBeInTheDocument();
  });

  it("keeps correction scope fixed and binds the support version only when preparing", async () => {
    const inspectBodies: Record<string, unknown>[] = [];
    const prepareBodies: Record<string, unknown>[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init?: RequestInit) => {
        const options = JSON.parse(String((init?.body as FormData).get("options"))) as Record<
          string,
          unknown
        >;
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        if (mode === "prepare") {
          prepareBodies.push(options);
          return jsonResponse({ summary: { id: "correction-review" }, page: { rows: [] } });
        }
        inspectBodies.push(options);
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
          proposed_start_date: "2025-01-01",
          proposed_end_date: "2025-01-31",
        });
      }),
    );
    const correction = {
      id: "11111111-1111-4111-8111-111111111111",
      financial_account_id: account.id,
      source_type: "standard_bank_pdf",
      statement_label: "Statement 2026-03-01 to 2026-04-30",
      source_filename: "later.pdf",
      start_date: "2026-03-01",
      end_date: "2026-04-30",
      total_rows: 1,
      imported_count: 0,
      suppressed_count: 1,
      skipped_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      statement_override_count: 0,
      is_hidden: false,
      version: 2,
      live_hidden_count: 0,
      created_at: "2026-05-01T00:00:00Z",
      updated_at: "2026-05-02T00:00:00Z",
      active_decisions: 2,
      reconciliation: {
        candidates: 2,
        singles: 2,
        ambiguous: 0,
        pairs: 2,
        pending: 0,
        exact: 1,
        confirmed: 1,
      },
    };
    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        correction={correction}
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );

    expect(screen.getByRole("heading", { name: "Correct previous decisions" })).toBeInTheDocument();
    expect(screen.getByText(/2 active decisions on that supporting statement/)).toBeInTheDocument();
    expect(
      screen.getByText(/Upload the later Standard Bank PDF statement later\.pdf/),
    ).toBeInTheDocument();
    const accountSelect = screen.getByLabelText("Financial account") as HTMLSelectElement;
    const formatSelect = screen.getByLabelText("Statement format") as HTMLSelectElement;
    expect(accountSelect).toBeDisabled();
    expect(formatSelect).toBeDisabled();
    expect(formatSelect).toHaveValue("standard_bank_pdf");

    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.4"], "later.pdf", { type: "application/pdf" })],
      },
    });
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() => expect(inspectBodies).toHaveLength(1));
    expect(inspectBodies[0]).toMatchObject({
      financial_account_id: account.id,
      source_kind: "standard_bank_pdf",
      start_date: "2026-03-01",
      end_date: "2026-04-30",
    });
    expect(inspectBodies[0]).not.toHaveProperty("correction");
    const startInput = screen.getByLabelText("Statement start date") as HTMLInputElement;
    const endInput = screen.getByLabelText("Statement end date") as HTMLInputElement;
    expect(startInput).toHaveValue("2026-03-01");
    expect(endInput).toHaveValue("2026-04-30");
    expect(startInput).toHaveAttribute("readonly");
    expect(endInput).toHaveAttribute("readonly");

    await user.click(screen.getByRole("button", { name: "Prepare review" }));
    await waitFor(() => expect(push).toHaveBeenCalledWith("/imports/review/correction-review"));
    expect(prepareBodies).toHaveLength(1);
    expect(prepareBodies[0]).toMatchObject({
      financial_account_id: account.id,
      source_kind: "standard_bank_pdf",
      start_date: "2026-03-01",
      end_date: "2026-04-30",
      correction: { id: correction.id, version: 2 },
    });
  });

  it("explains a stale correction upload without pretending activity changed", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string) => {
        const mode = new URL(url, "http://localhost").searchParams.get("mode");
        if (mode === "prepare") {
          return Promise.resolve(
            new Response(JSON.stringify({ error: "review_stale" }), {
              status: 409,
              headers: { "content-type": "application/json" },
            }),
          );
        }
        return jsonResponse({
          ...inspectResult("1"),
          detected_source_kind: "standard_bank_pdf",
          mapping: {},
        });
      }),
    );
    const correction = {
      id: "11111111-1111-4111-8111-111111111111",
      financial_account_id: account.id,
      source_type: "standard_bank_pdf",
      statement_label: "Statement 2026-03-01 to 2026-04-30",
      source_filename: "later.pdf",
      start_date: "2026-03-01",
      end_date: "2026-04-30",
      total_rows: 1,
      imported_count: 0,
      suppressed_count: 1,
      skipped_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      statement_override_count: 0,
      is_hidden: false,
      version: 2,
      live_hidden_count: 0,
      created_at: "2026-05-01T00:00:00Z",
      updated_at: "2026-05-02T00:00:00Z",
      active_decisions: 2,
      reconciliation: {
        candidates: 2,
        singles: 2,
        ambiguous: 0,
        pairs: 2,
        pending: 0,
        exact: 1,
        confirmed: 1,
      },
    };
    const user = userEvent.setup();
    const { container } = render(
      <ImportWorkspace
        correction={correction}
        accounts={[account]}
        reviews={[]}
        history={[]}
        initialTab="new"
        loadError={null}
        nextCursor={null}
      />,
    );
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["%PDF-1.4"], "other.pdf", { type: "application/pdf" })],
      },
    });
    await user.click(screen.getByRole("button", { name: "Inspect statement" }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Prepare review" })).toBeEnabled(),
    );
    await user.click(screen.getByRole("button", { name: "Prepare review" }));
    expect(
      await screen.findByText(/supporting statement or the uploaded file no longer matches/),
    ).toBeInTheDocument();
    expect(push).not.toHaveBeenCalled();
  });
});
