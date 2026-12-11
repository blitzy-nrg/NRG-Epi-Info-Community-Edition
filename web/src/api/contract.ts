import type { components } from './schema';

// The exact DTO types of the contract, verbatim. Their text, alignment and comments stay as written: never run
// a formatter over this file. ContractAssertions below checks the generated OpenAPI types against them.
type Scalar = string | number | boolean | null;      // a value in `values`, typed by the column family
type Values = { [fieldName: string]: Scalar };      // keyed by metaFields.Name

type FormSummary    = { viewId: number; name: string; pageCount: number };
type FormDefinition = { viewId: number; name: string; pages: PageDef[];
                        gridColumns: string[]; unsupportedCheckCode: Diagnostic[] };
type PageDef  = { pageId: number; name: string; position: number; fields: FieldDef[] };
type FieldDef = {
  name: string; fieldType: 'label' | 'group' | 'text' | 'multiline' | 'number' | 'date'
                         | 'checkbox' | 'option' | 'legalValues' | 'unsupported';
  prompt: string | null; tabIndex: number; pageId: number;
  unsupported: boolean;             // true exactly when fieldType is 'unsupported'
  unsupportedType: string | null;   // metaFieldTypes name, null when supported
  validation: { required: boolean; readOnly: boolean; maxLength: number | null;
                lower: number | string | null; upper: number | string | null; pattern: string | null };
  options: { value: string | number; label: string }[] | null;  // number for option, string for legalValues
};

type RecordDto     = { globalRecordId: string; uniqueKey: number; recStatus: 0 | 1;
                       position: number; count: number; values: Values };
type RecordSummary = { globalRecordId: string; uniqueKey: number; recStatus: 0 | 1; values: Values };
type SearchResult  = RecordSummary & { position: number };

type SaveRequest   = { values: Values };                                     // POST and PUT
type ListResponse  = { items: RecordSummary[]; total: number; page: number; pageSize: number };
type CountResponse = { count: number };
type SearchRequest = { criteria: { field: string; value: string | null }[]; includeDeleted?: boolean };
                     // value is always a string, operator prefix included (">=5"); null and "" both mean empty
type SearchResponse = { items: SearchResult[]; total: number; truncated: boolean };

type FieldEventRequest  = { event: 'FieldBefore' | 'FieldAfter' | 'FieldClick'; fieldName: string; values: Values };
type FieldEventResponse = { enabled: string[]; disabled: string[]; cleared: string[];
                            assigned: Values; dialogs: { message: string; title: string | null }[];
                            diagnostics: Diagnostic[] };
type Diagnostic = { severity: 'info' | 'warning' | 'error'; form: string; line: number | null;
                    command: string; message: string };   // line is null when no source line applies
export type { Scalar, Values, FormSummary, FormDefinition, PageDef, FieldDef, RecordDto, RecordSummary, SearchResult, SaveRequest, ListResponse, CountResponse, SearchRequest, SearchResponse, FieldEventRequest, FieldEventResponse, Diagnostic };

// Permission awareness: GET /api/forms/{viewId} answers with the flat FormDefinitionWithPermissions schema.
// The exact FormDefinition may not gain members, so the two permissions are declared beside it instead.
export type FormPermissions = { canInsert: boolean; canUpdate: boolean };
export type FormDefinitionWithPermissions = FormDefinition & FormPermissions;

// Compile-time drift check: tsc fails on the entry whose generated schema no longer matches its exact type.
// Each pair must be assignable both ways; the operands are wrapped in tuples so a union is compared whole
// rather than distributed. Mutual assignability alone accepts an optional member that one side lacks (for
// example a schema that drops SearchRequest.includeDeleted), so the top-level member names must match too.
type MutuallyAssignable<A, B> = [A] extends [B] ? ([B] extends [A] ? true : false) : false;
type Equivalent<A, B> = MutuallyAssignable<A, B> extends true ? MutuallyAssignable<keyof A, keyof B> : false;
type Assert<T extends true> = T;
type Schemas = components['schemas'];

// Trap: tsc assumes a comparison is related once it is three array levels deep (FormDefinition.pages ->
// PageDef.fields -> FieldDef.options), and caches every pair on that path as related. A drift in a nested
// shape is therefore caught only by an entry that compares it directly. So the nested shapes have entries of
// their own, and the entries run leaf first, before every composite that contains them.
export type ContractAssertions = [
  Assert<Equivalent<Scalar, Schemas['RecordDto']['values'][string]>>,
  Assert<Equivalent<Values, Schemas['RecordDto']['values']>>,
  Assert<Equivalent<Values, Schemas['FieldEventResponse']['assigned']>>,
  Assert<Equivalent<FieldDef['fieldType'], Schemas['FieldType']>>,
  Assert<Equivalent<FieldDef['validation'], Schemas['FieldValidation']>>,
  Assert<Equivalent<NonNullable<FieldDef['options']>[number], Schemas['FieldOption']>>,
  Assert<Equivalent<FieldDef, Schemas['FieldDef']>>,
  Assert<Equivalent<PageDef, Schemas['PageDef']>>,
  Assert<Equivalent<Diagnostic['severity'], Schemas['DiagnosticSeverity']>>,
  Assert<Equivalent<Diagnostic, Schemas['Diagnostic']>>,
  Assert<Equivalent<FormSummary, Schemas['FormSummary']>>,
  Assert<Equivalent<FormDefinition, Schemas['FormDefinition']>>,
  Assert<Equivalent<FormPermissions, Pick<Schemas['FormDefinitionWithPermissions'], 'canInsert' | 'canUpdate'>>>,
  Assert<Equivalent<FormDefinitionWithPermissions, Schemas['FormDefinitionWithPermissions']>>,
  Assert<Equivalent<RecordSummary, Schemas['RecordSummary']>>,
  Assert<Equivalent<RecordDto, Schemas['RecordDto']>>,
  Assert<Equivalent<SearchResult, Schemas['SearchResult']>>,
  Assert<Equivalent<SaveRequest, Schemas['SaveRequest']>>,
  Assert<Equivalent<ListResponse, Schemas['ListResponse']>>,
  Assert<Equivalent<CountResponse, Schemas['CountResponse']>>,
  Assert<Equivalent<SearchRequest['criteria'][number], Schemas['SearchCriterion']>>,
  Assert<Equivalent<SearchRequest, Schemas['SearchRequest']>>,
  Assert<Equivalent<SearchResponse, Schemas['SearchResponse']>>,
  Assert<Equivalent<FieldEventRequest, Schemas['FieldEventRequest']>>,
  Assert<Equivalent<FieldEventResponse['dialogs'][number], Schemas['DialogMessage']>>,
  Assert<Equivalent<FieldEventResponse, Schemas['FieldEventResponse']>>,
];
