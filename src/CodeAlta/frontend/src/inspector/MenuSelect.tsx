import { Fragment, type KeyboardEvent, type ReactElement } from "react";
import { Button, Menu, MenuDivider, MenuItem, PopoverNext } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";

/** One choice of a {@link MenuSelect}: its value, how it reads, and the group it is listed under when the list has groups. */
export type MenuSelectOption<T extends string = string> = Readonly<{
  value: T;
  label: string;
  icon?: ReactElement;
  group?: string;
  disabled?: boolean;
}>;

/** Where a key moves the focus in a list of `count` options from option `index` (-1: none has it); null for any other key. */
export function menuSelectKeyTarget(key: string, index: number, count: number): number | null {
  if (count === 0) return null;
  return key === "ArrowDown" ? Math.min(count - 1, index + 1) : key === "ArrowUp" ? Math.max(0, index - 1)
    : key === "Home" ? 0 : key === "End" ? count - 1 : null;
}

/** Up, Down, Home and End move through the options as they do in a native list. */
export function moveMenuOptionFocus(event: KeyboardEvent<HTMLUListElement>) {
  const items = Array.from(event.currentTarget.querySelectorAll<HTMLElement>("[role=option] > .bp6-menu-item:not(.bp6-disabled)"));
  const next = menuSelectKeyTarget(event.key, items.indexOf(document.activeElement as HTMLElement), items.length);
  if (next === null) return;
  event.preventDefault();
  items[next]!.focus();
}

/**
 * A choice among a few options as a dropdown of the application: a button that names what is chosen and opens a menu
 * with a check on it, in the place of the list of the system. Choosing the option that is already chosen changes nothing.
 */
export function MenuSelect<T extends string = string>({ id, value, options, disabled = false, fill = true, placeholder, ariaLabel, title, className, onChange }: Readonly<{
  id?: string;
  value: T | null | undefined;
  options: readonly MenuSelectOption<T>[];
  disabled?: boolean;
  /** Whether the button takes the width of its row (as in a property row), or only that of its text. */
  fill?: boolean;
  /** What the button reads when the value is none of the options. */
  placeholder?: string;
  ariaLabel?: string;
  title?: string;
  className?: string;
  onChange: (value: T) => void;
}>) {
  const shown = options.find(option => option.value === value) ?? null;
  const menu = (
    <Menu className="ca-menu-select-menu" role="listbox" aria-label={ariaLabel} onKeyDown={moveMenuOptionFocus}>
      {options.map((option, index) => (
        <Fragment key={option.value}>
          {option.group && option.group !== options[index - 1]?.group && <MenuDivider title={option.group} />}
          <MenuItem
            roleStructure="listoption"
            selected={option.value === value}
            disabled={option.disabled}
            icon={option.icon}
            text={option.label}
            onClick={() => { if (option.value !== value) onChange(option.value); }}
          />
        </Fragment>
      ))}
    </Menu>
  );
  return (
    <PopoverNext
      className={fill ? "ca-menu-select-target ca-menu-select-fill" : "ca-menu-select-target"}
      placement="bottom-start"
      matchTargetWidth={fill}
      content={menu}
      disabled={disabled}
      // The list opens on the option in use, not on its first one.
      onOpened={popover => popover.querySelector<HTMLElement>("[role=option][aria-selected=true] > .bp6-menu-item")?.focus()}
    >
      <Button
        id={id}
        className={className ? `ca-menu-select ${className}` : "ca-menu-select"}
        size="small"
        fill={fill}
        alignText="start"
        aria-haspopup="listbox"
        aria-label={ariaLabel}
        title={title}
        disabled={disabled}
        icon={shown?.icon}
        endIcon={<AppIcon name="chevronDown" size={13} />}
        data-value={value ?? ""}
      >
        {shown?.label ?? placeholder ?? value ?? ""}
      </Button>
    </PopoverNext>
  );
}
