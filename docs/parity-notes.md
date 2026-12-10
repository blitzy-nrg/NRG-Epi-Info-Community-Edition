# Parity notes: Data Entry web application

This file records the parity evidence for the Data Entry web application (`EpiInfo.Web.sln` and `web/`) against the legacy Windows Forms Enter module: environment drift, substituted legacy paths, seeded-schema findings, legacy defects kept, forced deviations, behaviours not carried, and every unmet item. It combines findings from the seed scripts and legacy source at `0b3ff56` with verification outcomes. In Gaps, a failing P0 criterion has the status `failing`, never skipped or hidden; an unmet P1 or P2 item has `skipped`, `not delivered` or `not verified`, and `not verified` also marks a P0 constraint check that cannot run as written (G-03).

## Environment

| Item | Value | Source |
|---|---|---|
| .NET SDK | `10.0.405` | `dotnet --version`. `global.json` pins `10.0.400` with `rollForward` `latestPatch` |
| Node.js | `v22.23.5` | `node --version`. `web/package.json` declares `engines` `>=22 <23` |
| `EpiRehearsal` collation | `SQL_Latin1_General_CP1_CI_AS` | `SELECT DATABASEPROPERTYEX('EpiRehearsal', 'Collation')`. `RECSTATUS` and `RecStatus` name the same column in this case-insensitive database; the code uses catalog spellings either way |
| `99_verify` gate | `9 checks, 0 failing` (exit 0) for both loads | At `dee8b7f2`, the gate passed directly after the fresh load (loader exit 0) and again at 04:26:36 UTC on 2026-12-10; at `16de070c`, it passed directly after the fresh load on 2026-12-10 (`init.sh` exit 0). Both runs verified the seed before tests wrote records and raised the totals (C-34) |

Routine verification: in-tree at `16de070c` (`16de070cc7293cefb78c3520e52adb5f32472d50`) against a freshly loaded `EpiRehearsal`, `dotnet build EpiInfo.Web.sln` exited 0 (0 warnings, 0 errors) and `dotnet test EpiInfo.Web.sln` exited 0 (`EpiInfo.Domain.Tests` 1,027, `EpiInfo.Data.Tests` 313, `EpiInfo.CheckCode.Tests` 1,332, `EpiInfo.Api.Tests` 642 passed; 0 failed and 0 skipped in each). In `web/`, `npm ci`, `npx tsc --noEmit -p tsconfig.json` (no diagnostics), `npm run lint`, `npm run build`, `npm test` (729 client tests passed in 9 files) and `npm run e2e` (1 test passed: `P0 SC-2: passed`, `P1 SC-10: field event effect: passed`, `P1 SC-12c: 360 px layout: passed`) all exited 0. Separately, `docker build` from a `git archive` of `16de070c` produced the P2 image that served `/health`, `/api/forms`, `/api/forms/1` and `/` with 200. The AAP 0.9.4 scan script exited 0 from the repository root: `secret scan: no findings`, `secret scan, README.md: no findings` and `DDL scan: no findings`. Historical run at `dee8b7f2` (`dee8b7f220e2d01c390de6de6a31869fc13e4374`): the .NET and client builds passed from a fresh archive; the in-tree tests passed (1,005 Domain, 231 Data, 1,327 CheckCode, 526 API and 425 client tests), all three smoke steps passed, the P2 image from that archive served the same routes with 200 and the scans found nothing.

## Legacy reference paths

| Requested path | Used path | Note |
|---|---|---|
| `grammar/EpiInfo.Enter.Grammar.grm` | `Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm` | The request's path is relative to the interpreter project; no root `grammar/` exists, and the used file is tracked at `0b3ff56`. The compiled tables `Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.cgt` and `Epi.Core/Resources/EpiInfo.Enter.Grammar.cgt` are neither read nor reused |
| Every other path listed in AAP 0.2.1 | As listed; no other missing path | `git ls-files` matched all planning counts: `Canvas*.cs` 3, `GuiMediator*.cs` 6, `Controls/*.cs` 6, `Query*.cs` 2, `Table*.cs` 2, `Epi.Core/Services/Fields/*` 70, `Epi.Data.SqlServer` 26, `Epi.Enter.CheckCodeEngine` 9, `Epi.Core.EnterInterpreter/Rules/*` 112 (54 under `Functions/`), `Epi.Windows` 159, and one match for each individually named path |

## Repository layout

- **`Tests/` versus `tests/`.** Legacy `Tests/` tracks `Tests/CreateMapImage.cs`, `Tests/Properties/AssemblyInfo.cs`, `Tests/Tests.csproj` and `Tests/packages.config`. `git ls-files -- 'Tests/EpiInfo*'` returned zero paths and `git ls-files -- 'tests/EpiInfo*'` returned 54. No case-insensitive filename collision or tracked `Directory.Build.*` under `tests/` was found; no index repair was needed.
- **`docs/`.** `docs/Home.md`, `docs/Home_EI7Grid.png` and `docs/Rates.docx` predate the two parity documents and show no index or working-tree diff from `0b3ff56a` (C-25).
- **`src/` and `web/`.** `git ls-tree -r --name-only 0b3ff56a -- src web docs` lists only the three legacy `docs/` files. This check was reconstructed from history; it is not a contemporaneous baseline or write log.

## Assumptions

Assumptions of AAP 0.7.2 that held: both forms loaded (`99_verify`: 9/9); records follow `UniqueKey` order and active/all counts matched direct SQL (`NavigationAndSearchTests`); the field-event scenarios use the subset (19/19 passed), both stored programs are in `metaViews.CheckCode`, and the diagnostics check reported only the planned FoodHistory entries; omitting the soft-delete page rewrite left page rows unchanged for both forms (`StoredDataContractTests`); legacy paths matched the selectors after the grammar substitution; `Tests/` and `tests/` did not collide (0 uppercase and 54 lowercase new paths, solution build passed); no seeded relate fields (`FieldTypeId` 20: 0); seeded `FKEY`s were all NULL (0 non-null per form); no Enter caller was outside `Epi Info 7.sln` (two additional menu entries inside `Epi.Core`, see Legacy callers of Enter); and `RECSTATUS` and `RecStatus` resolve to the same column (live `SQL_Latin1_General_CP1_CI_AS`).

| Assumption | Evidence | Result | Action |
|---|---|---|---|
| The supported types cover both forms | `MetadataReaderTests.SeededCommentLegalYesNoAndCommandButtonFieldsMapAsSpecified` passed against the live database: 18 CaseReport `Comment Legal` fields, 7 FoodHistory `Yes/No` fields and FoodHistory `GetCoordinates` | Does not hold | AAP 0.7.3 maps `Comment Legal` to `text` by the column rule, without an option list (C-20); `Yes/No` and `Command Button` map to `unsupported` |
| The 43 and 74 totals count every `metaFields` row | Live SQL found 64 CaseReport rows and 91 FoodHistory rows; `MetadataReaderTests` found three system rows in each form | Does not hold | 43 and 74 are the column-backed fields (C-24); see Seeded schema |
| Option and legal-value lists come from the metadata and `metaFields.SourceTableName` | No `Option` field is seeded. `MetadataReaderTests.OptionListsComeFromTheirMetadataSources` passed for both forms; `FormDefinitionBuilderTests.OptionListIsSplitUpToTheDoubleBarWithZeroBasedIntegerValues` passed with synthetic options | Partly holds (C-26) | The three seeded legal-value lists read `SourceTableName`.`TextColumnName`; option lists come from `metaFields.List` |
| Click is raised for the controls the request lists | Legacy `ClickFieldHandler` and `FieldChangeHandler` [Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:453-509, 603-629] | Partly holds (C-32) | The same controls raise Click, but a legacy legal-values Click follows a validated selection change, not a mouse click; recorded under Deviations |
| `src/`, `web/` and `docs/` hold no legacy content | `git ls-tree -r --name-only 0b3ff56a -- src web docs` lists no files under `src/` or `web/`, but lists `docs/Home.md`, `docs/Home_EI7Grid.png` and `docs/Rates.docx` | Partly holds (C-25) | Both parity documents were added beside the three legacy files; `git diff --stat 0b3ff56a` for those files was empty. See Repository layout |

## Seeded schema

- **Check-code column (C-01).** `metaViews.CheckCode` (`ntext NULL`) exists in the seeded schema [testdata/sql/01_metadata_schema.sql:90], and the active SQL Server creator defines it [Epi.Core/Data/Services/MetadataDbProvider.cs:9395-9406]. The dormant `MetadataTableScript.sql` omits it. Live SQL found `CheckCode` (`ntext NULL`) and a nonblank program for each form.
- **`DataTableName` (C-23).** Every seeded `metaFields.DataTableName` holds the base-table name (`CaseReport` on all 64 CaseReport rows, `FoodHistory` on all 91 FoodHistory rows). Page tables are therefore located as `metaViews.Name` + `PageId` and resolved in `sys.tables`: `CaseReport1`, `FoodHistory2` and `FoodHistory3` [testdata/sql/05_data_tables.sql:16, 74, 123].
- **Field totals (C-24).** The system rows are `UniqueKey`, `RecStatus` and `GlobalRecordId`, which have no `PageId`; no `ForeignKey` row is seeded. CaseReport rows are [testdata/sql/03_forms.sql:174-239] and FoodHistory rows [testdata/sql/03_forms.sql:240-332].

| Form | metaFields rows | System rows | Rows per page | Column-backed fields | Data fields | Not column-backed |
|---|---|---|---|---|---|---|
| CaseReport | 64 | 3 | 61 (page 1) | 43 | 43 | 18 (14 Label/Title, 4 Group) |
| FoodHistory | 91 | 3 | 55 (page 2) and 33 (page 3) | 74 | 67 (74 minus 7 Yes/No) | 14 (9 Label/Title, 4 Group, 1 Command Button) |

| Form | Column-backed fields by `metaFieldTypes` name |
|---|---|
| CaseReport | Text 16, Comment Legal 18, Date 4, Number 2, Phone Number 3 |
| FoodHistory | Checkbox 40, Date 7, Legal Values 3, Multiline 2, Number 6, Phone Number 1, Text 8, Yes/No 7 |

`MetadataReaderTests.PagesListEveryMetaFieldsRowOfTheirPageInTabIndexOrder` and `ColumnBackedAndDataFieldTotalsMatchSc8` passed for both forms against live SQL: CaseReport 61 page rows, 43 column-backed, 43 data fields; FoodHistory 55 + 33 page rows, 74 column-backed, 67 data fields.

- **Column capacity (C-30).** CaseReport `PhoneNumber` has no metadata `MaxLength` [testdata/sql/03_forms.sql:181] and an `nvarchar(20)` column [testdata/sql/05_data_tables.sql:20], so its effective `maxLength` is 20. The only seeded metadata `MaxLength` above 0 is CaseReport `Zip` (5) [testdata/sql/03_forms.sql:188].
- **Case-insensitive resolution.** The legal-values `TextColumnName` `LooseStoolsPerDay` [testdata/sql/03_forms.sql:284] resolves to the code-table column `loosestoolsperday` [testdata/sql/04_code_tables.sql:44]. The other two FoodHistory legal-values fields match their code tables ordinally. The `Comment Legal` code tables, whose metadata spellings differ from the catalog by case (for example `codeSex` and `codesex`), are never read, because those fields carry no option list (C-20).
- **Physical objects.** The live `sys.tables` and `sys.columns` matched both base tables, all three page tables, the expected column types and capacities, and the named code-table objects. The only page fields without columns were the 18 CaseReport and 14 FoodHistory non-data rows listed above, including `GetCoordinates`. There were no case-insensitive table or column ambiguities. `MetadataReaderTests.WritesSeededSchemaNotes` reported the expected `DataTableName` differences (C-23), with no unexpected missing physical object or type drift.
- **Required and read-only flags.** No seeded field sets `IsRequired` (C-28) or `IsEncrypted`. The read-only fields are CaseReport `StateIDNumber`, `CDCIDNumber` and `ReportedToCDCDate`, and FoodHistory `OnsetWeek`, which the FoodHistory `OnsetDate` After block assigns (see Deviations, C-17).
- **Patterns and bounds (C-37).**
  - Seeded patterns: `MM-DD-YYYY` on every date field (4 CaseReport, 7 FoodHistory); `###` on CaseReport `Age` and `AntibioticUseDays`; `###.#` on FoodHistory `FeverTemp`; `###-###-####` on the three CaseReport phone fields `PhoneNumber`, `PhysicianPhone` and `PersonCompletingFormPhone`.
  - Seeded bounds, all two-sided: CaseReport `Age` 0 to 120 and three dates (`OnsetDate`, `DiagnosisDate`, `ReportDate`) from `01-01-1900`; FoodHistory `FeverTemp` 80 to 110 and six dates from `01-15-2011`. Every date bound is written in the field's `MM-DD-YYYY` pattern.
  - Live SQL found no unparseable date bounds. `MetadataReaderTests.WritesSeededSchemaNotes` reported no unenforced seeded patterns.
  - A date pattern with a zone specifier (`z`, `zz`, `zzz`) or the standard format `U` formats range-message bounds using the API host's time zone, as legacy `DateField.GetRange` uses the workstation's [Epi.Core/Services/Fields/DateField.cs:329-346]. The browser cannot know the host's time zone, so it leaves that range check to the server and displays the server's message. No seeded pattern uses these formats. Proved by `RecordValidatorTests.DateRangeFailureFormatsBoundsUsingTheHostTimeZone` and the `validateField: date range` tests in `web/src/validation/validateField.test.ts`.
- **`FKEY`.** The seed inserts write NULL [testdata/sql/06_sample_records.sql:5-7; testdata/sql/07_synthetic_records.sql:4-6]. Live SQL and `MetadataReaderTests.SeededForeignKeysAreNull` found zero non-null `FKEY` values on each form.
- **`char`/`varchar` columns, and number columns that are not `float`.** Live SQL found zero of either in the three page tables.

## Field types

`FieldTypeMapper` matches `metaFieldTypes` names ignoring case and spaces, in the rule order of AAP 0.7.3.

| metaFieldTypes name | fieldType | Seeded on | Note |
|---|---|---|---|
| Text | text | CaseReport, FoodHistory | Alias |
| Label/Title | label | CaseReport, FoodHistory | No column |
| Comment Legal | text | CaseReport | Column rule (`nvarchar(255)`), with no option list (C-20) |
| Date | date | CaseReport, FoodHistory | Alias |
| Number | number | CaseReport, FoodHistory | Alias |
| Phone Number | text | CaseReport, FoodHistory | Alias |
| Group | group | CaseReport, FoodHistory | No column |
| Checkbox | checkbox | FoodHistory | Alias |
| Legal Values | legalValues | FoodHistory | Alias |
| Multiline | multiline | FoodHistory | Alias |
| Yes/No | unsupported | FoodHistory | Its `tinyint` column is never written |
| Command Button | unsupported | FoodHistory | `GetCoordinates`; no column |
| UniqueKey, RecStatus, GlobalRecordId | system | CaseReport, FoodHistory | Excluded from the definition, but known to `FormIndex` |

- No `Option` field is seeded.
- **List sources (C-26).** Option lists come from `metaFields.List`. Legal values come from `SourceTableName`.`TextColumnName`, keeping the first occurrence of each value, with `ORDER BY` only when `Sort` = 1. Every seeded `Legal Values` and `Comment Legal` field has `Sort` = 0, so the order is unspecified in both legacy and the new application.
- `MetadataReaderTests.FieldTypesFollowTheMappingRules` confirmed the 12 non-system `metaFieldTypes` names and mappings in the table against both live forms. The live `metaFields`/`metaFieldTypes` join also returned `UniqueKey`, `RecStatus` and `GlobalRecordId` once per form.

## Legacy defects

The three scenarios flagged `legacyDefect: true` in `testdata/scenarios/check_code_scenarios.json` assert the legacy behaviour exactly as written. The last row is a kept legacy validation rule that no scenario covers.

| Scenario | Form and event | Legacy behaviour kept | Why it is a defect | Test result |
|---|---|---|---|---|
| LY-02 | CaseReport `Sex.After` | Given `Sex` "2" and `Pregnant` "1", `Pregnant` is disabled and cleared | The check code enables `Pregnant` only when `Sex = "1"`, but code 1 is Male, so females get `Pregnant` disabled and cleared (`testdata/README.md` finding 1) | Passed: `CheckCodeScenarioTests.FieldEventScenario(scenarioId: "LY-02")`, asserting the legacy behaviour as written |
| LY-03 | CaseReport `LastName.Before` | Given `Sex` "2" and `Pregnant` "2", `Pregnant` is disabled and cleared | The same rule as LY-02, repeated in the `LastName` Before block (`testdata/README.md` finding 1) | Passed: `CheckCodeScenarioTests.FieldEventScenario(scenarioId: "LY-03")`, asserting the legacy behaviour as written |
| EC-AGE-03 | FoodHistory `DOB.After` | Given `DOB` 2000-02-29 and `DateofInterview` 2011-02-28, `ASSIGN AGE = YEARS(DOB, DateofInterview)` gives `Age` 11 | `YEARS` converts the elapsed days into a year count from year 1 (`new DateTime((later - earlier).Ticks).Year - 1` [Epi.Core.EnterInterpreter/Rules/Functions/Rule_Years.cs:46-72]), not a birthday age, which would be 10 (`testdata/README.md` finding 2) | Passed: `CheckCodeScenarioTests.FieldEventScenario(scenarioId: "EC-AGE-03")`, asserting the legacy behaviour as written |
| C-35 (no scenario id) | Any date field with one bound | `DateField.IsInRange` takes the missing bound as `DateTime.MinValue`, so a lower-only date bound rejects every date [Epi.Core/Services/Fields/DateField.cs:112-142]. Legacy also skips the check when both bounds have zero ticks, which an explicit `01-01-0001` bound gives; the new code checks that bound (see Deviations, C-35 explicit 0001-01-01 bound) | A bound on one side should leave the other side open. The behaviour is kept because validation is preserved, and no seeded date has a one-sided bound | Passed: both lower-only `OnsetDate` cases (2011-06-01 and 2030-01-01, under the `2011-01-15` lower bound) in `RecordValidatorTests.FailingValueReportsExactlyItsMessagesInCheckOrder`, and the `2011-01-15` lower-only case of `RecordValidatorTests.DateRangeUsesDtoBoundPresence` |

## Unsupported check code

Expected entries, derived from the seeded programs. CaseReport's program [testdata/sql/03_forms.sql:26-53] uses only the subset, so no diagnostic is expected for it. FoodHistory's program text starts at file line 55 [testdata/sql/03_forms.sql:55-161], so its program line n is file line 54 + n.

| Form | Line | Command | Severity | Message | Source |
|---|---|---|---|---|---|
| FoodHistory | 12 | `GEOCODE` | info | GEOCODE is not run; the statement was skipped. | `GEOCODE PatientAddress, Latitude, Longitude` inside `Field GetCoordinates` / `Click` [testdata/sql/03_forms.sql:64-66]; reported by `Analyze` |
| FoodHistory | 11 | `Click` | warning | GetCoordinates (Command Button) is not supported; its Click block is not run. | The `Click` block of the command button `GetCoordinates` (program lines 10-11; the line reported is that of the `Click` keyword); reported by `FormService` from `CheckCodeInterpreter.ListBlocks` |

The messages are those of `src/EpiInfo.CheckCode/Parsing/Ast.cs` and `src/EpiInfo.Api/Services/FormService.cs`. Actual diagnostics from `GET /api/forms/{viewId}` `unsupportedCheckCode`, with form, line and command: CaseReport none; FoodHistory exactly the two rows above (info, line 12, `GEOCODE`; warning, line 11, `Click`), asserted against the stored program by `CheckCodeScenarioTests.UnsupportedCheckCodeIsListedForBothForms`, which passes. In a P0-only build each form with a program carries instead the skeleton warning (command `CHECKCODE`, "Check code evaluation is not available in this build."), and that build is then also recorded in Gaps.

## Deviations

These rows differ from legacy without being among the eleven intentional changes; each is forced by a more specific rule of the request or by the stateless JSON contract. Rows 1 to 15 follow the order of the second table of AAP 0.9.3; later rows document differences found in this run. Test paths without a project prefix are under `tests/EpiInfo.Api.Tests/`.

| ID | Request rule | Legacy behaviour | Legacy file | New behaviour | Proving test or gap |
|---|---|---|---|---|---|
| C-17 | A value supplied for a read-only field is ignored and never written (AAP 0.9.2.9) | Check-code values assigned to read-only fields are saved; the save paths have no read-only filter | `Epi.Core/Data/Services/CollectedDataProvider.cs:1225-1392` | Shown, never written. On the seed this affects FoodHistory `OnsetWeek`, which is read-only and assigned by the `OnsetDate` After block | `tests/EpiInfo.Domain.Tests/Validation/RecordValidatorTests.cs`; `Integration/ValidationIntegrationTests.cs` |
| C-18 | A range failure uses `VALUE_NOT_IN_RANGE` (AAP 0.9.2.5) | Out-of-range dates show `INVALID_DATE_RANGE` | `Epi.Core/Services/Fields/DateField.cs:112-142` | `VALUE_NOT_IN_RANGE` | `tests/EpiInfo.Domain.Tests/Validation/RecordValidatorTests.cs`; `Integration/ValidationIntegrationTests.cs` |
| C-19 | One value per field, AND across criteria (AAP 0.9.2.2) | `" or "` in one find value becomes an OR group | `Epi.Windows.Enter/Dialogs/FindRecordDialog.cs:438` | Part of the value | `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs` |
| C-20 | A type in neither list follows the column rule (AAP 0.9.2.7) | `Comment Legal` renders as a code drop-down | `Epi.Core/Services/Fields/DDLFieldOfCommentLegal.cs`; `Epi.Windows.Enter/PresentationLogic/ControlFactory.cs:473-506` | Text input with no option list | `tests/EpiInfo.Domain.Tests/Metadata/FieldTypeMapperTests.cs`; `Integration/MetadataReaderTests.cs` |
| Yes/No | The mapping table makes Yes/No `unsupported` (AAP 0.9.2.7) | Renders a combo box and writes `tinyint` | `Epi.Windows.Enter/Controls/YesNoComboBox.cs:11` | Disabled placeholder; never written | `tests/EpiInfo.Domain.Tests/Metadata/FieldTypeMapperTests.cs`; `Integration/ReadEquivalenceTests.cs` (columns unchanged) |
| Command button | Command buttons are unsupported, so their Click blocks are never raised (AAP 0.9.2.10) | Command-button Click blocks run (FoodHistory `GetCoordinates`) | `Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:453-509` | Never raised; listed in `unsupportedCheckCode` | `Scenarios/GeocodeScenarioTests.cs` |
| Out-of-subset | Only the subset runs, and only for Field Before, After and Click (AAP 0.9.2.10) | Statements outside the subset, and view, page and record events, run | `Epi.Enter.CheckCodeEngine/EnterCheckCodeEngine.cs`; `Epi.Core.EnterInterpreter/Rules/` | Diagnosed and skipped | `tests/EpiInfo.CheckCode.Tests/RecoveryTests.cs`; `tests/EpiInfo.CheckCode.Tests/DiagnosticsTests.cs` |
| C-37 dates | The mapping table's "date input" and the values shape, dates as `YYYY-MM-DD` (AAP 0.9.2.2) | Dates display and parse with the field pattern (`MM-DD-YYYY` on every seeded date) | `Epi.Windows.Enter/Controls/DateTimePicker.cs`; `Epi.Core/Services/Fields/DateField.cs` | Browser date input; JSON `YYYY-MM-DD` | `web/src/fields/FormRenderer.test.tsx` |
| C-37 masks | Numbers are JSON numbers, which carry no typed text (AAP 0.9.2.2) | Number masks limit what the control accepts as typed, and the `None` limit counts the control's original text (39 characters) | `Epi.Windows.Enter/PresentationLogic/GuiMediator.cs:1389-1417` | Digit masks are judged on the canonical decimal of the JSON number. The `None` limit applies to the typed draft in the client and to the raw JSON token on the server, so a shorter JSON form of a longer typed number passes the server | `tests/EpiInfo.Domain.Tests/Values/FieldValueCodecTests.cs`; `tests/EpiInfo.Domain.Tests/Validation/RecordValidatorTests.cs`; `web/src/validation/validateField.test.ts` |
| C-32 | `FieldClick` on a mouse click of a checkbox, option or legal-values control (AAP 0.9.2.10) | A legal-values drop-down raises Click after a validated selection change | `Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:603-629` | `FieldClick` on a mouse click of the `<select>`, with the selection current at that moment; a changed selection reaches check code through `FieldAfter` | `web/src/checkcode/fieldEvents.test.tsx` |
| Culture | A server-side interpreter has no user culture | Text comparisons use the workstation culture (`CurrentCultureIgnoreCase`) | `Epi.Core.EnterInterpreter/Rules/Rule_CompareExp.cs:191-230` | The invariant culture | `tests/EpiInfo.CheckCode.Tests/EvaluatorTests.cs` |
| C-22 | The interpreter is stateless (AAP 0.9.2.10) | `EPIWEEK` of a missing date reuses the previous call's date, or throws on the first call | `Epi.Core.EnterInterpreter/Rules/Functions/Rule_EPIWEEK.cs:40-72` | An `error` diagnostic; the statement is skipped | `tests/EpiInfo.CheckCode.Tests/EpiWeekTests.cs`; `tests/EpiInfo.CheckCode.Tests/StatelessnessTests.cs` |
| C-33 | The exact DTO carries no group membership (AAP 0.9.2.4) | Group boxes contain the fields named in the group's `List` | `Epi.Core/Services/Fields/GrouplField.cs:229-231`; `Epi.Windows.Enter/PresentationLogic/ControlFactory.cs:612-620` | Positional sections: a group wraps the fields that follow it in `tabIndex` order on its page, up to the next group or the page end. Eight seeded fields differ: CaseReport `StateIDNumber`, `CDCIDNumber`, `ReportedToCDCDate`, `FooterLabel`, `FormBasedonCDC5260Rev052004`, `CenterFooter` and `Page1` render inside the `LaboratoryResults` section, and FoodHistory `BuyLastTenDays` inside `FoodsEaten` | `web/src/fields/FormRenderer.test.tsx` |
| No undelete | Deleted records are readable but not editable, and no restore is provided (AAP 0.9.2.2) | Deleted records can be undeleted | `Epi.Windows.Enter/Forms/EnterMainForm.cs:815-825` | No restore; PUT on a deleted record gives 409 `record_deleted` | `Contract/ErrorContractTests.cs`; `Contract/OpenApiDocumentTests.cs` (operation set) |
| Statement shape | The insert, update and delete statements of AAP 0.9.2.8 | Delete rewrites the page rows with unchanged values; insert sets the last-save stamps in a second statement | `Epi.Core/Data/Services/CollectedDataProvider.cs:927-1036`; `Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:641-692` | Page rows are not rewritten, and both stamp pairs are written in the `INSERT`; the stored end state is identical | `Integration/StoredDataContractTests.cs` |
| C-30 text length | Validate effective maximum length on save, with the client repeating the check for feedback (AAP 0.4.4, 0.4.11 and 0.9.2.9) | The single-line `TextBox` restricts input using the field's metadata `MaxLength` | `Epi.Windows.Enter/PresentationLogic/ControlFactory.cs:422-426` | The effective UTF-16 limit is the smaller of positive metadata `MaxLength` and bounded column capacity when both exist, or the available limit alone. Browser text inputs and text areas use the effective limit; on save the API rejects overlength values without writing, with `{prompt} must be at most {maxLength} characters.` (no legacy key, AAP 0.9.2.5) | `tests/EpiInfo.Domain.Tests/Metadata/FormDefinitionBuilderTests.cs::MaxLengthIsTheEffectiveLengthOfTheMetadataAndTheColumn`; `tests/EpiInfo.Api.Tests/Integration/ValidationIntegrationTests.cs::RejectedPostReportsEveryFailedCheckAndWritesNothing`; `web/src/validation/validateField.test.ts::rejects text longer than maxLength` |
| C-37 text/phone pattern | Validate text against its digit-and-literal pattern on save, with client feedback (AAP 0.4.11 and 0.9.2.9) | An `IPatternable` field gets a `MaskedTextBox` with the mask from `DataPatterns`; a phone field with an empty mask gets `CCCCCCCCCCCCCCCCCCCC` | `Epi.Windows.Enter/PresentationLogic/ControlFactory.cs:379-393`; `Epi.Core/Data/Services/AppData.cs:207` | The browser shows a pattern hint, not a typing mask. For a supported pattern such as `###-###-####`, the API checks non-empty text for the same length, ASCII digits in `#` positions and exact literals; otherwise it rejects the save without writing, with `{prompt} must match the pattern {pattern}.` | `tests/EpiInfo.Api.Tests/Integration/ValidationIntegrationTests.cs::RejectedPostReportsEveryFailedCheckAndWritesNothing`; `web/src/validation/validateField.test.ts::accepts a value with a digit at every slot and the literals in place`; `web/src/validation/validateField.test.ts::rejects a value of another length, a non-digit or a non-ASCII digit` |
| Permissions | Report `canInsert` and `canUpdate` from `HAS_PERMS_BY_NAME` on the data tables, disable the matching actions, and return 403 for a denied write (AAP 0.9.2.11). `canUpdate` requires UPDATE on the base table and every page table (AAP 0.4.4) | `CheckAndSetPermissions` returns true for null permissions or `FullPermissions`, and false without metadata SELECT. Otherwise INSERT must be granted on the base and every page; UPDATE is checked on the base, but on pages only if INSERT is allowed. SQL Server checks concatenate the unqualified table name | `Epi.Windows.Enter/Forms/EnterMainForm.cs:1458-1505`; `Epi.Data.SqlServer/SqlDatabase.cs:1847-1870` | `PermissionReader` resolves the metadata, binds the quoted, schema-qualified name, and combines UPDATE grants independently of INSERT. The client disables New when INSERT is denied and Save and Delete on existing records when UPDATE is denied; the API rejects denied writes with 403 `permission_denied` | `tests/EpiInfo.Api.Tests/Integration/PermissionTests.cs::FormDefinitionReportsTheLoginsPermissionsOnEveryDataTable` (seeded login); `tests/EpiInfo.Api.Tests/Contract/PermissionContractTests.cs::Update_permission_alone_allows_update_and_delete`; `tests/EpiInfo.Api.Tests/Contract/PermissionContractTests.cs::An_update_or_delete_without_update_permission_is_permission_denied_whatever_the_record_state`; `web/src/state/recordSession.test.ts::disables Save and Delete of an existing record when the form allows no update` (matrix M-47 and M-87) |
| Go To | A go-to entry that is not an integer shows "Enter a position from 1 to N." and sends nothing; an out-of-range integer is clamped to `1..count` (AAP 0.4.6) | An entry of `0`, or one containing `*`, goes to the last record; an empty entry restores the current record number; any other entry is passed to `int.Parse`, which throws for text that is not an integer | `Epi.Windows.Enter/Forms/EnterMainForm.cs:883-914` | With records available, `0` loads position 1 and an integer above the count loads the last position. Text containing `*`, an empty entry, and malformed text such as `abc` or `1.5` show the message without sending a request | `web/src/state/recordSession.test.ts::rejects a go-to entry that is not an integer and clamps one that is` (matrix M-89) |
| C-35 explicit 0001-01-01 bound | Date range: no check when both bounds are null; otherwise `lower <= d <= upper`, with a null bound taken as `DateTime.MinValue` (AAP 0.4.11) | `IsInRange` returns true when both bound tick counts are 0, so an explicit `01-01-0001` lower bound with no upper, or two `01-01-0001` bounds, skips the range check | `Epi.Core/Services/Fields/DateField.cs:112-142` | The check is skipped only when both definition bounds are null. An explicit `0001-01-01` bound is compared on the server and in the client: with no upper bound, `2020-01-01` fails with `VALUE_NOT_IN_RANGE`. No seeded date has such a bound | `tests/EpiInfo.Domain.Tests/Validation/RecordValidatorTests.cs::DateRangeUsesDtoBoundPresence`; the `checks DTO date bounds` cases in `web/src/validation/validateField.test.ts` (matrix M-90) |
| Search multiline | For non-empty multiline criteria, compare the first 255 characters for equality using a bound string; `null` and `""` yield `IS NULL` (AAP 0.9.2.2 and 0.4.11, C-29) | Find trims each text-box entry, rejects blanks with `INVALID_SEARCH_QUERY` without searching, and strips a leading `>=`, `<=`, `<>`, `>` or `<` (`>=5` becomes `5`; multiline equality ignores the operator). The provider takes `LIKE` first for operands containing `%`, `*` or `?`, inlining the pattern with `*` replaced by `%`, apostrophes removed and `?` unchanged. Multiline equality binds `DbType.AnsiString` (`varchar`), which can substitute characters outside the database code page before comparison | `Epi.Core/Data/Services/CollectedDataProvider.cs` (`GetSearchRecords`, L2185-2222); `Epi.Windows.Enter/Dialogs/FindRecordDialog.cs` (L365-374, L610-641, L743-772) | `SUBSTRING(field, 1, 255) = SUBSTRING(@p, 1, 255)` uses the untrimmed operand bound as `DbType.String` (`nvarchar`), size `-1`; `%`, `*`, `?`, `'` and comparison prefixes are literal text. `null` or `""` yields `IS NULL` | `tests/EpiInfo.Data.Tests/StatementBuilderTests.cs::A_multiline_criterion_holding_wildcards_stays_a_bound_prefix_equality`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::MultilineValueIsAPrefixEqualityWithTheValueUnchanged`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::EmptyMultilineValueMatchesNull` (matrix M-91) |
| Search dates | Require a real `YYYY-MM-DD` operand for a non-empty criterion and bind it as `DbType.DateTime2` from `0001-01-01` (AAP 0.9.2.2 and 0.4.11) | Find parses with `DateTime.Parse` in the workstation culture. The provider binds `DbType.DateTime` (SQL `datetime`), so a parsed operand before `1753-01-01` cannot be bound and the search fails | `Epi.Windows.Enter/Dialogs/FindRecordDialog.cs:483-506`; `Epi.Core/Data/Services/CollectedDataProvider.cs:2162-2167` | A non-ISO or invalid date yields 400 `invalid_criteria`. Valid operands are bound at midnight as `DbType.DateTime2` and compare normally even before `1753-01-01`; for the seeded SQL `datetime` columns, which cannot store earlier dates, `<1700-01-01` matches nothing and `>1700-01-01` matches every non-null date in the searched set | `tests/EpiInfo.Api.Tests/Integration/NavigationAndSearchTests.cs::DateOperandsBefore1753CompareAgainstEveryStoredDate`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::DateOperatorAndOperandAreParsed`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::DateOperandThatIsNotARealIsoDateIsRejected` (matrix M-92) |
| Search checkbox values | Accept only `true` or `false` ignoring case and bind a Boolean; an empty criterion is invalid (AAP 0.9.2.2 and 0.4.11, C-29) | Find accepts the configured `RepresentationOfYes`/`RepresentationOfNo` labels (default `Yes`/`No`, case-sensitive) or `(+)`/`(-)` and rejects blank input. The provider maps those labels and symbols, as well as `1`/`0`, to Boolean equality and maps a null operand to `IS NULL` | `Epi.Windows.Enter/Dialogs/FindRecordDialog.cs:511-553`; `Epi.Core/Configuration_Static.cs:710-711`; `Epi.Core/Data/Services/CollectedDataProvider.cs:2022-2043` | Exactly `true` or `false` ignoring case yields equality with a bound Boolean. Null, empty and other values return 400 `invalid_criteria` with "Enter true or false." | `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::CheckboxValueIsTrueOrFalseIgnoringCase`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::CheckboxValueOtherThanTrueOrFalseIsRejected`; `tests/EpiInfo.Domain.Tests/Search/SearchCriterionParserTests.cs::EmptyNumberOptionOrCheckboxCriterionIsInvalid` (matrix M-93) |

A passing proving test shows that the new rule holds, not that legacy is matched. Any further difference the run finds is recorded under Gaps or Legacy defects, never accepted silently.

## Not carried

Under the legacy disposition rule of AAP 0.4.10, a legacy behaviour is carried only when the request's scope list or contract tables name it.

- **Restore of deleted records (undelete):** no restore is provided, and a PUT on a deleted record returns 409.
- **Save on navigation:** Before each move and before closing the form, legacy saves a dirty record if it is not an empty new record and passes required-field validation; a failed required-field check cancels the move [Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:144-152, 237-247; Epi.Windows.Enter/Forms/EnterMainForm.cs:2056-2077; Epi.Windows.Enter/PresentationLogic/GuiMediator.cs:350-371]. The web client requires an explicit Save for draft values; when a move, Open, New, Forms or a load Retry would replace unsaved values, it offers **Keep editing** or **Discard changes** without saving, with a separate warning that the save may have completed if the create outcome is unknown (see `web/src/startup/launchParams.test.tsx`: `keeps the draft until discarding from %s`, `keeps Find results available when discarding is canceled`, `does not retry a position load over edits without confirmation` and `warns before leaving an uncertain create and never posts again on discard`).
- **View, page, record and navigation events:** only Field Before, After and Click run.
- **Check-code commands beyond the subset:** diagnosed and skipped, never executed.
- **Repeat-last:** no scope item or contract names it.
- **Field encryption:** `IsEncrypted` fields are `unsupported` placeholders and are never written; none is seeded.
- **Page-row repair on form open:** reads never write (DATA-01); a missing page row is inserted only by an update that supplies a field of that page.
- **Table creation:** the database schema is never changed.
- **OR-within-field search values (C-19):** one value per field, AND across criteria.
- **Printing and every viewer:** outside the scope of AAP 0.2.2.
- **The SQLite store (G-01):** deferred; see Gaps.
- **Relate fields and child forms (G-02):** deferred; see Gaps.

## Validation message keys

The texts are read from `Epi.Core/SharedStrings.resx` and carried exactly by `src/EpiInfo.Domain/Validation/ValidationMessages.cs` and `web/src/validation/messages.ts`; the lines are verified at `0b3ff56`.

| Key | SharedStrings.resx lines | Text as carried | Note |
|---|---|---|---|
| `FIELD_IS_REQUIRED_LONG` | 637-638 | `{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, save data, or close the form.` | The resx trailing space is dropped; `{0}` is the prompt (the field name when null) and `{1}` the page name |
| `VALUE_NOT_IN_RANGE` | 1362-1363 | `Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}` | Two spaces before "Maximum"; used for number and date ranges (C-18) |
| `ENTER_VALID_NUMBER` | 980-981 | `Please enter a valid number.` | Number and option type failures |
| `ENTER_VALID_DATE` | 971-972 | `Please enter a valid date.` | Date type failures |
| `MAX_NONE_MASK_DIGITS_EXCEEDED` | 2033-2034 | `Mask digit of type None cannot exceed 40 digits. Please make smaller.` | Exceeded number digit patterns |
| `INVALID_DROPDOWN_VALUE` | 1278-1279 | `The value entered is invalid. Please click the drop-down arrow or press the down arrow key to see a list of valid choices.` | A value outside `options` |

Keys not found: none. At `dee8b7f2`, `grep -nA1` in `Epi.Core/SharedStrings.resx` confirmed all six key and value line pairs above.

## Lockfile review

Outcomes only, from the review of AAP 0.6.3 run after `npm ci` in `web/`.

- Direct dependencies at `dee8b7f2`: `web/package.json` and `packages[""]` of `web/package-lock.json` agree by name and exact version for all 3 dependencies and 10 dev dependencies; all 13 match the AAP 0.6.1 pins.
- Resolved packages: 250 installed directories with a named `package.json`, counted by walking `web/node_modules` and its nested `node_modules` and expanding scope directories (53 scoped and 12 nested instances, with overlap possible).
- Flagged packages: `web/node_modules/playwright-core` (`1.65.2`), web-font class, for three Codicon `.ttf` files under `lib/vite/`: `dashboard/assets/codicon-DCmgc-ay.ttf`, `recorder/assets/codicon-DCmgc-ay.ttf` and `traceViewer/codicon.DCmgc-ay.ttf`. No package name or keyword flags, and no other shipped fonts.
- Approved exception: `npm explain playwright-core` shows only the dev dependency chain `@playwright/test` → `playwright` → `playwright-core`. The Vite production module graph has no Playwright modules, and the built files contain no Playwright or Codicon assets.
- `web/dist` at `dee8b7f2`: no font files and one stylesheet, `assets/index-BnzrjWqP.css`. The Vite production graph has only `src/styles/tokens.css` and `src/styles/app.css` as CSS inputs; the stylesheet contains `--color-bg` and `--radius-pill` from `tokens.css` and `.forms-list` and `.workspace` from `app.css`.

A flagged package is an approved exception only when it is a transitive dependency of a development tool and the built client neither imports nor contains it; any other flag, or a barred file in `web/dist`, fails the review.

## Legacy callers of Enter

`git grep` repeated the six AAP 0.7.1 selectors over tracked files outside `src/`, `tests/` and `web/`: `Enter.exe` (case-insensitive), `GetProcessesByName("Enter")`, `Epi.Windows.Enter` in `*.csproj`, `*.sln` and `*.vdproj`, `EnterWindowsModule`, `CreateModuleInstance("Enter")` and `AddModulesRow` with `"Enter"`. The documented selectors in this file are not callers.

The scan confirmed the executable launches, project references, process lookup, module registration and dispatch in AAP 0.7.1. It also found two menu launch configurations that the planning table omits:

- `Execute Enter.EXE` [Epi.Core/Resources/Configuration/Measles_CB_GUI.mnu:1590] is embedded in `Epi.Core` [Epi.Core/Epi.Core.csproj:1548].
- `Execute Enter.exe` [Epi.Core/Resources/Configuration/EpiInfo.mnu.2:86] is a `None` item with no `CopyToOutputDirectory` [Epi.Core/Epi.Core.csproj:1719]. The file specifies a launch but the project item does not copy it into the build output.

Both belong to `Epi.Core` [Epi Info 7.sln:30]. `Setup` [Epi Info 7.sln:102] is packaging, not a caller, including the additional `Enter.exe` entry [Setup/Setup.vdproj:6011-6015]. `InternalsVisibleTo("Enter")` [Epi.Core/Properties/AssemblyInfo.cs:27] grants friend access, not a launch. Hits inside `Epi.Windows.Enter` are self-references; its solution entry [Epi Info 7.sln:15] declares the project, not a caller. No caller was found outside `Epi Info 7.sln`; the web application adds no integration with these callers.

## Performance (P2)

In `web/` at `16de070c`, `node scripts/latency-report.mjs` exited 0 after 100 sequential calls per endpoint on CaseReport (SC-11). The report launched its own loopback API against the isolated rehearsal database. The targets are report-only.

| Endpoint | Attempted | Succeeded | Failed | p95 ms | Target ms | Met |
|---|---|---|---|---|---|---|
| `GET /api/forms/{viewId}/records/at/{position}` | 100 | 100 | 0 | 221.6 | 300 | yes |
| `POST /api/forms/{viewId}/records` | 100 | 100 | 0 | 82.3 | 500 | yes |

Historical measurement from the `dee8b7f2` archive: GET p95 260.8 ms and POST p95 134.8 ms, both meeting their targets (100 attempts, 100 successes and 0 failures per endpoint).

## Coverage (P2)

At `16de070c`, `dotnet test <project> --collect:"XPlat Code Coverage"` exited 0 for both projects and wrote their `coverage.cobertura.xml` reports with `coverlet.collector` 6.0.4. Both package rates met the 80% target, which is report-only, never a build failure.

| Assembly | Line coverage | Target | Source |
|---|---|---|---|
| `EpiInfo.Domain` | 91.19% | 80% | `tests/EpiInfo.Domain.Tests` report, `line-rate` 0.9119 for the `EpiInfo.Domain` package |
| `EpiInfo.CheckCode` | 97.72% | 80% | `tests/EpiInfo.CheckCode.Tests` report, `line-rate` 0.9772 for the `EpiInfo.CheckCode` package |

The CheckCode report's top-level `line-rate` of 53.79% (1,886 of 3,506 lines) includes the referenced `EpiInfo.Domain` package (`line-rate` 0.0217 in that report), so it is not the `EpiInfo.CheckCode` package rate.

Historical `dee8b7f2` package rates: `EpiInfo.Domain` 91.17% and `EpiInfo.CheckCode` 96.95%; both met the target, and the assembly-reference guard passed.

## Gaps

The table records unmet criteria and their evidence. Failing P0 tests remain in the suite, unskipped, and are listed as `failing`.

SC-9: data 5 of 5 passed; field events 19 of 19 passed; skipped: none

| Gap | Tier | Item or criterion | What is unmet | Evidence | Status |
|---|---|---|---|---|---|
| G-01 | P2 | SQLite `IDataStore` (C-13) | Not built: the request's tests use only `EpiRehearsal`, so a SQLite store could not be verified, and the P2 permissions read SQL Server `HAS_PERMS_BY_NAME`; `Microsoft.Data.Sqlite` is not added | AAP 0.9.1 deliberate deferral | not delivered |
| G-02 | P2 | Relate fields and child forms | They need a parent-child navigation design and `FKEY` writes that the endpoint table and the stored-data contract do not define; relate fields stay `unsupported` placeholders, and neither seeded form has a relate field | AAP 0.9.1 deliberate deferral; `SELECT COUNT(*) FROM metaFields WHERE FieldTypeId = 20` returned 0 | not delivered |
| G-03 | P0 | Constraint: a reserved-word field saves correctly (C-27) | The SQL Server round trip is not run, because no seeded field name is a reserved word and no schema or metadata change is allowed | Covered database-free by `tests/EpiInfo.Data.Tests/SqlIdentifierTests.cs` and `tests/EpiInfo.Data.Tests/StatementBuilderTests.cs`; the seeded round trips use the same statement builders | not verified |
| G-04 | P2 | `docs/parity-matrix.md` rows M-08 and M-42: two legacy behaviours that no test proves | Both are implemented, but no test exercises them, so neither row can be `matched`: the update's page-row repair, where a page `UPDATE` that affects no row inserts the row [Epi.Core/Data/Services/CollectedDataProvider.cs:1360-1380], implemented in `src/EpiInfo.Data/Records/RecordWriter.cs`; and `FieldClick` on an option (radio) control once it has toggled [Epi.Windows.Enter/PresentationLogic/GuiMediator.Event.Handlers.cs:453-509], implemented in `web/src/checkcode/fieldEvents.ts`. No option field is seeded | `docs/parity-matrix.md` M-08 and M-42, New test id `none` | not verified |
| G-05 | P0 | `char`/`varchar` writes beyond the column's byte limit (AAP 0.4.4, effective `maxLength`) | AAP 0.4.4 routes byte overflow after the UTF-16 length check through SQL Server's truncation error. `src/EpiInfo.Data/Sql/DbParameters.cs` refuses two cases before the page command because SQL Server would otherwise store changed text without an error: it drops trailing spaces when only those spaces overflow, and substitutes characters the column's code page cannot represent. Both refusals still return 500 after rollback with nothing written; other representable over-width text is bound unchanged for SQL Server to report truncation (2628 in the provider probe) | `tests/EpiInfo.Data.Tests/DbParametersTests.cs`: `AddWrite_refuses_only_a_trailing_space_overflow_sql_server_would_drop` and `AddWrite_rejects_text_the_target_code_page_cannot_represent` (filtered class run: `Passed: 106`). The application round trip against SQL Server is not verified: no `char`/`varchar` form column is seeded and no schema change is allowed | failing |
| G-06 | P0 | P0-first tier gate (AAP 0.5.3, 0.9.1) | The P1 parser and P2 Dockerfile and latency report landed before P0's `web/index.html`; no commit holds a complete P0-only tree. History is unchanged. | `git log --oneline dee8b7f2`, newest first: #77 `cf1e63f0` parser/evaluator; #37 `e464e323` Dockerfile/latency; #1 `dee8b7f2` Vite entry. Recomposed `dee8b7f220e2d01c390de6de6a31869fc13e4374` outside the checkout: removed the AAP 0.4.1 later-tier-only files, substituted the P0 forms and regenerated OpenAPI. The composition used comment-only `tokens.css` and structural-only `app.css` (field grid, sticky bars, visually hidden class, and layout for field controls, tables and dialogs; no colour, state or motion rules); source and built CSS scans found zero hits. .NET build exit 0 (0 warnings); .NET tests 1,709 passed, 0 failed, 0 skipped; `npm ci`, lint and build exit 0; Vitest 290 passed; Playwright exit 0 (1 passed), `P0 SC-2: passed`, both P1 steps `not-delivered`. | failing |
| G-07 | P0 | SC-3: stored-data assertions written before the repository code (AAP 0.10.1) | The tracked writer first appears at `18f7de53` and the assertions at `7373c9c6`. No independently frozen pre-writer characterization of the create, update and soft-delete contract was found. History is not rewritten and the direct-SQL assertions stay unchanged in the suite | `git log --format='%h %ad %s' --diff-filter=A` for the two paths: `18f7de53 Wed Dec 9 19:42:38 2026 +0000 Add record endpoints and the transactional record writer`; `7373c9c6 Wed Dec 9 21:30:38 2026 +0000 Add database integration tests for stored-data contract, validation, concurrency, SQL safety and permissions` | failing |
| G-09 | P0 | Sorted legal-values code columns that SQL Server cannot order directly (M-28) | With `Sort` = 1, requested sorting is not applied to `image` columns or columns whose SQL type the catalog does not report; their values remain in query order, with a field note. For `text`, `ntext` and `xml`, ordering via `CONVERT(nvarchar(max), ...)` has not been shown to match legacy ordering on SQL Server. No seeded code column uses these types, all seeded legal-values fields have `Sort` = 0, and the schema cannot be changed for a test. | Database-free: `tests/EpiInfo.Data.Tests/StatementBuilderTests.cs::Code_list_order_depends_on_sort_and_the_resolved_column_type` | failing |
| G-10 | P2 | Live SQL Server permissions for a restricted login | The seed does not provision a login that can INSERT but not UPDATE or is denied on one page table. No test changes grants, so those outcomes and the restricted login's catalog visibility are not verified live. | `PermissionTests::PermissionStatementsCheckEveryDataTableOnSqlServer` and `PermissionTests::PermissionStatementsHandleMissingPagesOnSqlServer`; filtered `PermissionTests` run: `Passed: 7` | not verified |

`ScenarioCatalog.KnownGaps` was empty and no SC-9 scenario was skipped. `GET /api/forms/2` returned FoodHistory's `GEOCODE` and `Click` diagnostics in `unsupportedCheckCode`, not the skeleton warning. Both P1 smoke steps and both P2 measurement targets passed at `16de070c` and in the earlier `dee8b7f2` run, so none requires a gap row.
