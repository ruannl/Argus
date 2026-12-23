/**
 * Type surface for the Phase 1 walkthrough fixture. The fixture is plain ESM
 * JavaScript because Playwright loads it directly; the Next type check still
 * needs the module's exports declared.
 */
export type FixtureSession = Record<string, unknown>;

export function assertIsolatedTarget(env: Record<string, string | undefined>): {
  backend: string;
  origin: string;
};

export function createFixtureSession(
  env?: Record<string, string | undefined>,
): Promise<FixtureSession>;

export function abandonOwnedReviews(config: FixtureSession): Promise<void>;

export function getStatement(config: FixtureSession, statementId: string): Promise<FixtureSession>;

export function deleteStatement(
  config: FixtureSession,
  statementId: string,
): Promise<FixtureSession>;

export function setCategoryArchived(
  config: FixtureSession,
  categoryId: string,
  archived: boolean,
): Promise<FixtureSession>;

export function createCategory(
  config: FixtureSession,
  displayName: string,
  kind?: string,
): Promise<FixtureSession>;

export function commitTupleRequest(
  config: FixtureSession,
  reviewId: string,
  version: number,
  hash: string,
): Promise<{ status: number; body: unknown }>;

export function prepareCase(
  config: FixtureSession,
  spec: {
    task: string;
    scenario: string;
    caseKey: string;
    label: string;
    priorIndex: number;
  },
): Promise<FixtureSession>;

export function writeManifest(
  config: FixtureSession,
  cases: unknown[],
  extra?: Record<string, unknown>,
): Promise<void>;

export function verifyStatementRows(
  config: unknown,
  fixture: unknown,
  statementId: string,
): Promise<Record<string, unknown>>;
