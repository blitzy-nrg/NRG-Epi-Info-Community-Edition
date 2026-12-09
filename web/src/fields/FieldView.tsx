import { useId } from 'react';
import type { FieldDef } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { fieldRenderer } from './fieldRegistry';
import type { FieldControlProps } from './fieldRegistry';

export type FieldViewProps = {
  field: FieldDef;
  draft: FieldDraft;
  errors?: readonly string[];
  disabled: boolean;               // caller's verdict: record deleted, or a check-code `disabled` override
  onChange: (draft: FieldDraft) => void;
  onFocus?: () => void;
  onBlur?: () => void;
  onControlClick?: (draft: FieldDraft, fromControlItself: boolean) => void;
};

/**
 * One field of a page that is not a group: its prompt, its control and its error text. Groups are drawn by
 * GroupSection. The control is chosen by `fieldRegistry.ts`; this component only lays out what surrounds it.
 *
 * The prompt is the `<label>` of the control, or the field name when the prompt is null, shown exactly as
 * stored. An option field is labelled by the legend its RadioGroup renders, so it gets no `<label>` here.
 * Each message in `errors` is rendered under the control in the given order and linked to it through
 * `aria-describedby`. The component validates nothing, calls no API and holds no check-code logic: the caller
 * supplies the messages and the disabled verdict, and receives every handler call unchanged.
 */
export function FieldView({
  field,
  draft,
  errors,
  disabled,
  onChange,
  onFocus,
  onBlur,
  onControlClick,
}: FieldViewProps): JSX.Element {
  const inputId = useId();
  const prompt = field.prompt ?? field.name;
  const messages = errors ?? [];
  const invalid = messages.length > 0;
  const errorId = (index: number): string => `${inputId}-error-${index}`;
  const describedBy = invalid ? messages.map((_, index) => errorId(index)).join(' ') : undefined;
  const wrapperClass = invalid ? 'field field--invalid' : 'field';
  const renderer = fieldRenderer(field);

  if (renderer.kind === 'input') {
    const { Control } = renderer;
    const controlProps: FieldControlProps = {
      field,
      inputId,
      draft,
      // As legacy SetControlProperties does, a read-only field stays disabled whatever the caller decides, so a
      // check-code ENABLE never opens it; the caller's verdict governs every other field.
      disabled: field.validation.readOnly || disabled,
      invalid,
      describedBy,
      onChange,
      onFocus,
      onBlur,
      onControlClick,
    };
    return (
      <div className={wrapperClass} data-field={field.name}>
        {renderer.labelling === 'label' ? (
          <label htmlFor={inputId} className="field-label">
            {prompt}
          </label>
        ) : null}
        <Control {...controlProps} />
        {messages.map((message, index) => (
          <p key={errorId(index)} id={errorId(index)} className="field-error">
            {message}
          </p>
        ))}
      </div>
    );
  }

  if (renderer.kind === 'label') {
    const { Component } = renderer;
    return (
      <div className={wrapperClass} data-field={field.name}>
        <Component field={field} />
      </div>
    );
  }

  // A group never reaches this component in normal use. If one does, it is shown as an unsupported field rather
  // than failing the page; its placeholder comes from the registry, the only place a fieldType is mapped, and
  // names the group's own type because it is given the original field.
  const placeholder =
    renderer.kind === 'unsupported' ? renderer : fieldRenderer({ ...field, fieldType: 'unsupported' });
  return (
    <div className={wrapperClass} data-field={field.name}>
      {/* A span, not a label: no input exists to label, and the placeholder never takes a value. */}
      <span className="field-label">{prompt}</span>
      {placeholder.kind === 'unsupported' ? <placeholder.Component field={field} /> : null}
    </div>
  );
}
