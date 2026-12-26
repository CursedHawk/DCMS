import { Children, type ReactElement, type ReactNode } from 'react';

/*
 * @dcms/ui's Select as the browser's own: Radix positions its popup in a loop jsdom never settles,
 * which costs a minute a choice. For `vi.mock('@dcms/ui', …)`.
 */
type Props = { children?: ReactNode; value?: string; onValueChange?: (v: string) => void; disabled?: boolean };
type Part = ReactElement<{ children?: ReactNode; id?: string; 'aria-label'?: string }>;

export const nativeSelect = {
  Select: ({ children, value, onValueChange, disabled }: Props) => {
    const [trigger, content] = Children.toArray(children) as Part[];
    return (
      <select id={trigger.props.id} aria-label={trigger.props['aria-label']} value={value} disabled={disabled} onChange={(e) => onValueChange?.(e.target.value)}>
        <option value="" />
        {content.props.children}
      </select>
    );
  },
  SelectItem: ({ value, children }: Props) => <option value={value}>{children}</option>,
  SelectGroup: ({ children }: Props) => <optgroup>{children}</optgroup>,
  SelectLabel: () => null,
};
