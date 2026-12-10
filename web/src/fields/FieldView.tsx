import { useId } from 'react';
import type { FieldDef } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { fieldPrompt, fieldRenderer } from './fieldRegistry';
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
 * The control's `<label>` shows the prompt verbatim, or the field name when the prompt is null or blank.
 * An option field is labelled by the legend its RadioGroup renders. Its sizing span only reserves space for
 * that legend in the shared label row and is hidden from assistive technology.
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
  const prompt = fieldPrompt(field);
  const messages = errors ?? [];
  const invalid = messages.length > 0;
  const errorId = (index: number): string => `${inputId}-error-${index}`;
  const wrapperClass = invalid ? 'field field--invalid' : 'field';
  const renderer = fieldRenderer(field);

  if (renderer.kind === 'input') {
    const { Control } = renderer;
    // As legacy SetControlProperties does, a read-only field stays disabled whatever the caller decides, so a
    // check-code ENABLE never opens it; the caller's verdict governs every other field.
    const controlDisabled = field.validation.readOnly || disabled;
    const required = field.validation.required && !controlDisabled;
    const requiredId = required && renderer.describesRequired ? `${inputId}-required` : undefined;
    const descriptionIds = messages.map((_, index) => errorId(index));
    if (requiredId !== undefined) {
      descriptionIds.unshift(requiredId);
    }
    const controlProps: FieldControlProps = {
      field,
      prompt,
      inputId,
      draft,
      disabled: controlDisabled,
      required,
      invalid,
      describedBy: descriptionIds.length > 0 ? descriptionIds.join(' ') : undefined,
      onChange,
      onFocus,
      onBlur,
      onControlClick,
    };
    return (
      <div className={required ? `${wrapperClass} field--required` : wrapperClass} data-field={field.name}>
        {renderer.labelling === 'label' ? (
          <label htmlFor={inputId} className="field-label">
            {prompt}
          </label>
        ) : (
          <span aria-hidden="true" className="field-label field-label--legend-size" data-prompt={prompt} />
        )}
        <Control {...controlProps} />
        {requiredId !== undefined ? <span id={requiredId} hidden>Required</span> : null}
        <div className="field-errors" aria-live="polite">
          {messages.map((message, index) => (
            <p key={errorId(index)} id={errorId(index)} className="field-error">
              {message}
            </p>
          ))}
        </div>
      </div>
    );
  }

  if (renderer.kind === 'label') {
    const { Component } = renderer;
    return (
      <div className={wrapperClass} data-field={field.name}>
        <Component field={field} prompt={prompt} />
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
      {placeholder.kind === 'unsupported' ? <placeholder.Component field={field} prompt={prompt} /> : null}
    </div>
  );
}
