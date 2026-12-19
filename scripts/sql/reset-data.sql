\set ON_ERROR_STOP on
-- Run with psql -X -v confirm_db=THE_DATABASE_NAME. Stop all writers first.
BEGIN;
SET LOCAL lock_timeout = '10s';
SELECT set_config('powerlines.confirm_db', :'confirm_db', true);
DO $$
BEGIN
    IF current_setting('powerlines.confirm_db') IS DISTINCT FROM current_database() THEN
        RAISE EXCEPTION 'Reset refused. Connected to %, confirmation does not match.', current_database();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory"
                   WHERE "MigrationId" = '20261107174847_RemoveLegacyReportingTables') THEN
        RAISE EXCEPTION 'Reset refused. Expected the Power Lines Web schema.';
    END IF;
END $$;

CREATE TEMP VIEW reset_counts AS
    SELECT 'fixtures' AS table_name, count(*) AS rows FROM public.fixtures
    UNION ALL SELECT 'results', count(*) FROM public.results
    UNION ALL SELECT 'match_odds', count(*) FROM public.match_odds
    UNION ALL SELECT 'market_quotes', count(*) FROM public.market_quotes
    UNION ALL SELECT 'import_statuses', count(*) FROM public.import_statuses
    UNION ALL SELECT 'forecast_snapshots', count(*) FROM public.forecast_snapshots
    UNION ALL SELECT 'forecast_settlements', count(*) FROM public.forecast_settlements
    UNION ALL SELECT 'calibration_artifacts', count(*) FROM public.calibration_artifacts
    UNION ALL SELECT 'evaluation_runs', count(*) FROM public.evaluation_runs;

\echo Before reset
TABLE reset_counts;
-- Deliberately no CASCADE. Unexpected dependencies must abort the transaction.
TRUNCATE TABLE public.forecast_settlements, public.forecast_snapshots,
    public.market_quotes, public.calibration_artifacts, public.evaluation_runs,
    public.import_statuses, public.match_odds, public.fixtures, public.results
    RESTART IDENTITY;
\echo After reset
TABLE reset_counts;
DROP VIEW pg_temp.reset_counts;
COMMIT;
