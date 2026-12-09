/*
 * Hand-written React 18 declarations (decision C-03).
 *
 * react and react-dom 18 ship no TypeScript declarations, and the package list
 * admits no type package, so this ambient file types the part of React the
 * client uses: the hooks, Fragment, StrictMode, createRoot, the synthetic
 * events and the intrinsic elements with their attributes. It is a global
 * declaration file (no top-level import or export), picked up through the
 * tsconfig include.
 *
 * skipLibCheck is on because the declarations of @testing-library/react are
 * written against the full @types/react surface. Only library declaration
 * files go unchecked; application code is still checked strictly against the
 * types below, so a wrongly typed or undeclared prop is a compile error.
 *
 * No element accepts a style attribute: all styling lives in
 * web/src/styles/app.css. React is imported by name only, as in
 * import { useState } from 'react'; there is no default export.
 */

declare module 'react' {
  /* ------------------------------------------------------------ Core types */

  export type Key = string | number;

  export interface ReactElement<P = unknown, T = unknown> {
    type: T;
    props: P;
    key: string | null;
  }

  // bigint is left out: React 18 cannot render it.
  export type ReactNode =
    | ReactElement
    | string
    | number
    | boolean
    | null
    | undefined
    | Iterable<ReactNode>;

  export type PropsWithChildren<P> = P & { children?: ReactNode };

  export type ComponentType<P> = (props: P) => ReactElement | null;

  export type FC<P> = ComponentType<P>;

  export type JSXElementConstructor<P> = (props: P) => ReactNode;

  export interface ExoticComponent<P> {
    (props: P): ReactElement | null;
    readonly $$typeof: symbol;
  }

  /* -------------------------------------------------------- State and refs */

  export type Dispatch<A> = (value: A) => void;

  export type SetStateAction<S> = S | ((prevState: S) => S);

  export type Reducer<S, A> = (prevState: S, action: A) => S;

  export interface RefObject<T> {
    readonly current: T | null;
  }

  export interface MutableRefObject<T> {
    current: T;
  }

  export type RefCallback<T> = (instance: T | null) => void;

  export type Ref<T> = RefCallback<T> | RefObject<T> | null;

  export type DependencyList = readonly unknown[];

  // A plain `() => void` lets TypeScript ignore the returned value. The
  // type-only brand keeps the cleanup return checked without adding an export at runtime.
  // eslint-disable-next-line @typescript-eslint/no-invalid-void-type -- Cleanups return no value.
  export type Destructor = () => void | { readonly __effectCleanup: unique symbol };

  // eslint-disable-next-line @typescript-eslint/no-invalid-void-type -- No value, or a sync cleanup.
  export type EffectCallback = () => void | Destructor;

  /* --------------------------------------------------------------- Context */

  export interface ProviderProps<T> {
    value: T;
    children?: ReactNode;
  }

  export interface Context<T> {
    Provider: ExoticComponent<ProviderProps<T>>;
    displayName?: string;
  }

  /* ------------------------------------------------------ Synthetic events */

  // The DOM event types are reached through globalThis because this module's
  // own MouseEvent, FocusEvent and KeyboardEvent shadow them.
  export interface SyntheticEvent<T = Element, E = Event> {
    nativeEvent: E;
    currentTarget: EventTarget & T;
    target: EventTarget;
    bubbles: boolean;
    cancelable: boolean;
    defaultPrevented: boolean;
    isTrusted: boolean;
    eventPhase: number;
    timeStamp: number;
    type: string;
    preventDefault(): void;
    stopPropagation(): void;
    isDefaultPrevented(): boolean;
    isPropagationStopped(): boolean;
    persist(): void;
  }

  export interface ChangeEvent<T = Element> extends SyntheticEvent<T> {
    target: EventTarget & T;
  }

  export interface FocusEvent<T = Element> extends SyntheticEvent<T, globalThis.FocusEvent> {
    target: EventTarget & T;
    relatedTarget: EventTarget | null;
  }

  // target stays EventTarget: a click may land on a descendant, and the
  // legal-values click rule compares event.target with event.currentTarget.
  export interface MouseEvent<T = Element> extends SyntheticEvent<T, globalThis.MouseEvent> {
    altKey: boolean;
    ctrlKey: boolean;
    metaKey: boolean;
    shiftKey: boolean;
    button: number;
    buttons: number;
    clientX: number;
    clientY: number;
    detail: number;
  }

  export interface KeyboardEvent<T = Element> extends SyntheticEvent<T, globalThis.KeyboardEvent> {
    key: string;
    code: string;
    altKey: boolean;
    ctrlKey: boolean;
    metaKey: boolean;
    shiftKey: boolean;
    repeat: boolean;
    getModifierState(key: string): boolean;
  }

  // An alias, not an empty interface, which no-empty-object-type bars.
  export type FormEvent<T = Element> = SyntheticEvent<T>;

  export type ReactEventHandler<T = Element> = (event: SyntheticEvent<T>) => void;

  export type MouseEventHandler<T = Element> = (event: MouseEvent<T>) => void;

  export type ChangeEventHandler<T = Element> = (event: ChangeEvent<T>) => void;

  export type FocusEventHandler<T = Element> = (event: FocusEvent<T>) => void;

  export type KeyboardEventHandler<T = Element> = (event: KeyboardEvent<T>) => void;

  export type FormEventHandler<T = Element> = (event: FormEvent<T>) => void;

  /* ----------------------------------------------------------------- Hooks */

  export function useState<S>(initialState: S | (() => S)): [S, Dispatch<SetStateAction<S>>];
  export function useState<S = undefined>(): [S | undefined, Dispatch<SetStateAction<S | undefined>>];

  export function useReducer<S, A>(reducer: Reducer<S, A>, initialState: S): [S, Dispatch<A>];
  export function useReducer<S, A, I>(
    reducer: Reducer<S, A>,
    initialArg: I,
    init: (arg: I) => S,
  ): [S, Dispatch<A>];

  export function useEffect(effect: EffectCallback, deps?: DependencyList): void;

  export function useLayoutEffect(effect: EffectCallback, deps?: DependencyList): void;

  // Overload order matters: useRef<HTMLInputElement>(null) skips the first
  // (null is not an HTMLInputElement) and resolves to RefObject, the type an
  // element's ref attribute takes.
  export function useRef<T>(initialValue: T): MutableRefObject<T>;
  export function useRef<T>(initialValue: T | null): RefObject<T>;
  export function useRef<T = undefined>(): MutableRefObject<T | undefined>;

  export function useCallback<T extends (...args: never[]) => unknown>(
    callback: T,
    deps: DependencyList,
  ): T;

  export function useMemo<T>(factory: () => T, deps: DependencyList): T;

  export function useId(): string;

  export function createContext<T>(defaultValue: T): Context<T>;

  export function useContext<T>(context: Context<T>): T;

  /* ------------------------------------------------------------ Components */

  export const Fragment: ExoticComponent<{ children?: ReactNode }>;

  export const StrictMode: ExoticComponent<{ children?: ReactNode }>;

  /* ---------------------------------------------------- Element attributes */

  export type Booleanish = boolean | 'true' | 'false';

  export interface AriaAttributes {
    'aria-label'?: string;
    'aria-labelledby'?: string;
    'aria-describedby'?: string;
    'aria-controls'?: string;
    'aria-errormessage'?: string;
    'aria-invalid'?: Booleanish | 'grammar' | 'spelling';
    'aria-selected'?: Booleanish;
    'aria-modal'?: Booleanish;
    'aria-disabled'?: Booleanish;
    'aria-busy'?: Booleanish;
    'aria-hidden'?: Booleanish;
    'aria-expanded'?: Booleanish;
    'aria-required'?: Booleanish;
    'aria-readonly'?: Booleanish;
    'aria-atomic'?: Booleanish;
    'aria-pressed'?: Booleanish | 'mixed';
    'aria-checked'?: Booleanish | 'mixed';
    'aria-live'?: 'off' | 'assertive' | 'polite';
    'aria-current'?: Booleanish | 'page' | 'step' | 'location' | 'date' | 'time';
    'aria-haspopup'?: Booleanish | 'menu' | 'listbox' | 'tree' | 'grid' | 'dialog';
  }

  export interface DOMAttributes<T> {
    children?: ReactNode;
    onClick?: MouseEventHandler<T>;
    onDoubleClick?: MouseEventHandler<T>;
    onMouseDown?: MouseEventHandler<T>;
    onMouseUp?: MouseEventHandler<T>;
    onChange?: ChangeEventHandler<T>;
    onInput?: FormEventHandler<T>;
    onSubmit?: FormEventHandler<T>;
    onReset?: FormEventHandler<T>;
    onInvalid?: FormEventHandler<T>;
    onFocus?: FocusEventHandler<T>;
    onBlur?: FocusEventHandler<T>;
    onKeyDown?: KeyboardEventHandler<T>;
    onKeyUp?: KeyboardEventHandler<T>;
  }

  // key is declared here because TypeScript applies JSX.IntrinsicAttributes to
  // components only, never to intrinsic elements such as a keyed <li>.
  // style and dangerouslySetInnerHTML are deliberately absent.
  export interface HTMLAttributes<T> extends AriaAttributes, DOMAttributes<T> {
    key?: Key | null;
    ref?: Ref<T>;
    id?: string;
    className?: string;
    role?: string;
    title?: string;
    lang?: string;
    tabIndex?: number;
    hidden?: boolean;
    dir?: 'ltr' | 'rtl' | 'auto';
  }

  export type HTMLInputTypeAttribute =
    | 'text'
    | 'search'
    | 'tel'
    | 'email'
    | 'url'
    | 'password'
    | 'number'
    | 'date'
    | 'time'
    | 'datetime-local'
    | 'month'
    | 'week'
    | 'checkbox'
    | 'radio'
    | 'button'
    | 'submit'
    | 'reset'
    | 'hidden'
    | 'file'
    | 'range'
    | 'color'
    | 'image';

  export interface InputHTMLAttributes<T> extends HTMLAttributes<T> {
    type?: HTMLInputTypeAttribute;
    name?: string;
    list?: string;
    placeholder?: string;
    autoComplete?: string;
    pattern?: string;
    form?: string;
    value?: string | number;
    defaultValue?: string | number;
    checked?: boolean;
    defaultChecked?: boolean;
    disabled?: boolean;
    readOnly?: boolean;
    required?: boolean;
    autoFocus?: boolean;
    maxLength?: number;
    minLength?: number;
    size?: number;
    min?: number | string;
    max?: number | string;
    step?: number | string;
    inputMode?: 'none' | 'text' | 'tel' | 'url' | 'email' | 'numeric' | 'decimal' | 'search';
  }

  export interface TextareaHTMLAttributes<T> extends HTMLAttributes<T> {
    name?: string;
    value?: string;
    defaultValue?: string;
    placeholder?: string;
    autoComplete?: string;
    form?: string;
    disabled?: boolean;
    readOnly?: boolean;
    required?: boolean;
    autoFocus?: boolean;
    maxLength?: number;
    minLength?: number;
    rows?: number;
    cols?: number;
  }

  export interface SelectHTMLAttributes<T> extends HTMLAttributes<T> {
    name?: string;
    autoComplete?: string;
    form?: string;
    value?: string | number;
    defaultValue?: string | number;
    disabled?: boolean;
    required?: boolean;
    multiple?: boolean;
    autoFocus?: boolean;
    size?: number;
  }

  export interface OptionHTMLAttributes<T> extends HTMLAttributes<T> {
    value?: string | number;
    label?: string;
    disabled?: boolean;
  }

  export interface ButtonHTMLAttributes<T> extends HTMLAttributes<T> {
    type?: 'button' | 'submit' | 'reset';
    disabled?: boolean;
    autoFocus?: boolean;
    name?: string;
    form?: string;
    value?: string | number;
  }

  export interface LabelHTMLAttributes<T> extends HTMLAttributes<T> {
    htmlFor?: string;
    form?: string;
  }

  export interface OutputHTMLAttributes<T> extends HTMLAttributes<T> {
    htmlFor?: string;
    name?: string;
    form?: string;
  }

  export interface FormHTMLAttributes<T> extends HTMLAttributes<T> {
    noValidate?: boolean;
    name?: string;
    autoComplete?: string;
  }

  export interface FieldsetHTMLAttributes<T> extends HTMLAttributes<T> {
    disabled?: boolean;
    name?: string;
    form?: string;
  }

  export interface ThHTMLAttributes<T> extends HTMLAttributes<T> {
    scope?: 'col' | 'row' | 'colgroup' | 'rowgroup';
    colSpan?: number;
    rowSpan?: number;
    abbr?: string;
  }

  export interface TdHTMLAttributes<T> extends HTMLAttributes<T> {
    colSpan?: number;
    rowSpan?: number;
    headers?: string;
  }

  export interface OlHTMLAttributes<T> extends HTMLAttributes<T> {
    start?: number;
    reversed?: boolean;
  }

  export interface DialogHTMLAttributes<T> extends HTMLAttributes<T> {
    open?: boolean;
    onCancel?: ReactEventHandler<T>;
    onClose?: ReactEventHandler<T>;
  }

  // For a skip-navigation or in-page link; the client renders no other anchor.
  export interface AnchorHTMLAttributes<T> extends HTMLAttributes<T> {
    href?: string;
    target?: string;
    rel?: string;
  }
}

// Under "jsx": "react-jsx" TypeScript requires this module and checks every
// JSX expression against the JSX namespace it exports.
declare module 'react/jsx-runtime' {
  import type {
    AnchorHTMLAttributes,
    ButtonHTMLAttributes,
    DialogHTMLAttributes,
    FieldsetHTMLAttributes,
    FormHTMLAttributes,
    HTMLAttributes,
    InputHTMLAttributes,
    Key,
    LabelHTMLAttributes,
    OlHTMLAttributes,
    OptionHTMLAttributes,
    OutputHTMLAttributes,
    ReactElement,
    ReactNode,
    SelectHTMLAttributes,
    TdHTMLAttributes,
    TextareaHTMLAttributes,
    ThHTMLAttributes,
  } from 'react';

  export { Fragment } from 'react';

  export function jsx(type: unknown, props: unknown, key?: Key): ReactElement;

  export function jsxs(type: unknown, props: unknown, key?: Key): ReactElement;

  export namespace JSX {
    export type Element = ReactElement;

    // A tag may be an intrinsic element or any component, including one that
    // returns ReactNode; its props are still checked from its first parameter.
    export type ElementType = keyof IntrinsicElements | ((props: never) => ReactNode);

    export interface ElementChildrenAttribute {
      children: unknown;
    }

    export interface IntrinsicAttributes {
      key?: Key | null;
    }

    // Every element the client renders. A tag missing here, or a camelCase
    // attribute missing from its interface, is a compile error.
    export interface IntrinsicElements {
      a: AnchorHTMLAttributes<HTMLAnchorElement>;
      article: HTMLAttributes<HTMLElement>;
      aside: HTMLAttributes<HTMLElement>;
      br: HTMLAttributes<HTMLBRElement>;
      button: ButtonHTMLAttributes<HTMLButtonElement>;
      caption: HTMLAttributes<HTMLTableCaptionElement>;
      code: HTMLAttributes<HTMLElement>;
      datalist: HTMLAttributes<HTMLDataListElement>;
      dialog: DialogHTMLAttributes<HTMLDialogElement>;
      div: HTMLAttributes<HTMLDivElement>;
      em: HTMLAttributes<HTMLElement>;
      fieldset: FieldsetHTMLAttributes<HTMLFieldSetElement>;
      figcaption: HTMLAttributes<HTMLElement>;
      figure: HTMLAttributes<HTMLElement>;
      footer: HTMLAttributes<HTMLElement>;
      form: FormHTMLAttributes<HTMLFormElement>;
      h1: HTMLAttributes<HTMLHeadingElement>;
      h2: HTMLAttributes<HTMLHeadingElement>;
      h3: HTMLAttributes<HTMLHeadingElement>;
      h4: HTMLAttributes<HTMLHeadingElement>;
      h5: HTMLAttributes<HTMLHeadingElement>;
      h6: HTMLAttributes<HTMLHeadingElement>;
      header: HTMLAttributes<HTMLElement>;
      hr: HTMLAttributes<HTMLHRElement>;
      input: InputHTMLAttributes<HTMLInputElement>;
      label: LabelHTMLAttributes<HTMLLabelElement>;
      legend: HTMLAttributes<HTMLLegendElement>;
      li: HTMLAttributes<HTMLLIElement>;
      main: HTMLAttributes<HTMLElement>;
      nav: HTMLAttributes<HTMLElement>;
      ol: OlHTMLAttributes<HTMLOListElement>;
      option: OptionHTMLAttributes<HTMLOptionElement>;
      output: OutputHTMLAttributes<HTMLOutputElement>;
      p: HTMLAttributes<HTMLParagraphElement>;
      section: HTMLAttributes<HTMLElement>;
      select: SelectHTMLAttributes<HTMLSelectElement>;
      small: HTMLAttributes<HTMLElement>;
      span: HTMLAttributes<HTMLSpanElement>;
      strong: HTMLAttributes<HTMLElement>;
      table: HTMLAttributes<HTMLTableElement>;
      tbody: HTMLAttributes<HTMLTableSectionElement>;
      td: TdHTMLAttributes<HTMLTableCellElement>;
      textarea: TextareaHTMLAttributes<HTMLTextAreaElement>;
      tfoot: HTMLAttributes<HTMLTableSectionElement>;
      th: ThHTMLAttributes<HTMLTableCellElement>;
      thead: HTMLAttributes<HTMLTableSectionElement>;
      tr: HTMLAttributes<HTMLTableRowElement>;
      ul: HTMLAttributes<HTMLUListElement>;
    }
  }
}

declare module 'react-dom/client' {
  import type { ReactNode } from 'react';

  export interface Root {
    render(children: ReactNode): void;
    unmount(): void;
  }

  export interface RootOptions {
    identifierPrefix?: string;
    onRecoverableError?: (error: unknown) => void;
  }

  // Element is the DOM global here.
  export function createRoot(container: Element | DocumentFragment, options?: RootOptions): Root;
}

// For return-type annotations such as (): JSX.Element. JSX expressions are
// still checked against the namespace of react/jsx-runtime above, and the
// import() type form keeps this file a global declaration file.
declare namespace JSX {
  export type Element = import('react').ReactElement;
}
