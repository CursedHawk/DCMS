import Form, { getDefaultRegistry } from '@rjsf/core';
import type { ArrayFieldTemplateItemType, ArrayFieldTemplateProps, IconButtonProps, RJSFSchema, RegistryWidgetsType } from '@rjsf/utils';
import validator from '@rjsf/validator-ajv8';
import { ArrowDown, ArrowUp, Copy, Plus, X } from 'lucide-react';
import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, cn, SortableArea, useSortableItem } from '@dcms/ui';
import { buildUiSchema } from './schemaUi';

/**
 * RJSF's stock buttons render their only content as `<i class="glyphicon ...">`,
 * a Bootstrap icon font this app does not load — so out of the box the add,
 * remove and reorder controls are invisible empty boxes. These templates replace
 * them with the icon set the rest of the admin uses, and give them real
 * accessible names instead of relying on `title`.
 */
function toolbarButton(icon: React.ReactNode, label: string) {
  return function ToolbarButton({
    icon: _icon,
    iconType: _iconType,
    uiSchema: _uiSchema,
    registry: _registry,
    // RJSF inlines `flex:1` and bold text on toolbar buttons to stretch them
    // across a Bootstrap column; dropped so they keep their square icon size.
    style: _style,
    className,
    ...props
  }: IconButtonProps) {
    return (
      <Button
        type="button"
        variant="outline"
        size="icon"
        aria-label={label}
        title={label}
        className={cnMerge('h-8 w-8 shrink-0', className)}
        {...props}
      >
        {icon}
      </Button>
    );
  };
}

/** RJSF passes Bootstrap grid classes we do not want; keep only our own. */
function cnMerge(ours: string, theirs?: string) {
  const keep = (theirs ?? '')
    .split(' ')
    .filter((c) => c && !c.startsWith('col-') && !c.startsWith('btn'))
    .join(' ');
  return keep ? `${ours} ${keep}` : ours;
}

const AddButton = ({
  icon: _icon,
  iconType: _iconType,
  uiSchema: _uiSchema,
  registry: _registry,
  className,
  ...props
}: IconButtonProps) => (
  <Button
    type="button"
    variant="outline"
    size="sm"
    className={cnMerge('mt-2', className)}
    {...props}
  >
    <Plus className="h-4 w-4" />
    Add item
  </Button>
);

const { ArrayFieldTemplate: StockArray, ArrayFieldItemTemplate: StockItem } = getDefaultRegistry().templates;

/** RJSF's own list, whose items can be dragged too (ADR 0049); its arrow buttons stay. */
function SortableArray(props: ArrayFieldTemplateProps) {
  return (
    <SortableArea onMove={(from, to) => props.items[from]?.onReorderClick(from, to)()}>
      <StockArray {...props} />
    </SortableArea>
  );
}

function SortableArrayItem(props: ArrayFieldTemplateItemType) {
  const { t } = useTranslation();
  const movable = (props.hasMoveUp || props.hasMoveDown) && !props.disabled && !props.readonly;
  const { ref, handle, dragging } = useSortableItem({
    id: useId(),
    index: props.index,
    label: t('dnd.item', { position: props.index + 1 }),
    disabled: !movable,
  });
  return (
    <div ref={ref} className={cn('flex items-start gap-1', dragging && 'relative z-10 bg-background shadow-lg')}>
      <span className="mt-4 shrink-0">{handle}</span>
      <StockItem {...props} className={`${props.className} min-w-0 flex-1`} />
    </div>
  );
}

const templates = {
  ArrayFieldTemplate: SortableArray,
  ArrayFieldItemTemplate: SortableArrayItem,
  ButtonTemplates: {
    AddButton,
    RemoveButton: toolbarButton(<X className="h-4 w-4" />, 'Remove item'),
    MoveUpButton: toolbarButton(<ArrowUp className="h-4 w-4" />, 'Move item up'),
    MoveDownButton: toolbarButton(<ArrowDown className="h-4 w-4" />, 'Move item down'),
    CopyButton: toolbarButton(<Copy className="h-4 w-4" />, 'Copy item'),
  },
};


/**
 * JSON-Schema-driven form (react-jsonschema-form). Controlled via formData/onChange;
 * the default submit button is suppressed — callers provide their own save action.
 * Styled through the `.dcms-rjsf` scope in index.css.
 *
 * `widgets` lets a caller register custom RJSF widgets (e.g. a media picker for
 * fields declared with `"format": "media"`); the matching uiSchema is derived
 * automatically from the schema.
 *
 * `formContext` reaches every widget through `registry.formContext`. It carries what a
 * widget needs but a schema cannot describe — the Meta connection widget's Sync-now
 * button needs the id of the instance being edited, and that is a property of the
 * dialog, not of the field.
 */
export function SchemaForm({
  schema,
  formData,
  onChange,
  widgets,
  formContext,
}: {
  schema: RJSFSchema;
  formData: unknown;
  onChange: (data: unknown) => void;
  widgets?: RegistryWidgetsType;
  formContext?: Record<string, unknown>;
}) {
  return (
    <div className="dcms-rjsf">
      <Form
        schema={schema}
        uiSchema={buildUiSchema(schema, Object.keys(widgets ?? {}))}
        formData={formData}
        validator={validator}
        templates={templates}
        widgets={widgets}
        formContext={formContext}
        onChange={(e) => onChange(e.formData)}
        liveValidate={false}
        showErrorList={false}
      >
        <></>
      </Form>
    </div>
  );
}
