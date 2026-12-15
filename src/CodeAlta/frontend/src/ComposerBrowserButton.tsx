import { useContext, useEffect, useRef, useState } from "react";
import { Button, Menu, MenuItem, PopoverNext, PopupKind } from "@blueprintjs/core";
import { AppIcon } from "./AppIcon";
import { moveMenuOptionFocus } from "./inspector/MenuSelect";
import type { ComposerBrowserView } from "./pluginStatus";
import { PluginUiContext } from "./pluginUi";
import { useShellLanguage } from "./shellLanguage";
import { pluginShortText } from "./settings/settingsCatalog";

/**
 * Combined browser launcher and browser picker split button in the composer's top bar.
 * Saves horizontal space compared to separate browser-launch and browser-status chips while
 * keeping active/profile state visible via a status dot, full details in the tooltip, and
 * one-click browser switching in the dropdown menu.
 */
export function ComposerBrowserButton({ browser, projectId, sessionId, onOpenBuiltIn, onRunCommand }: {
  browser: ComposerBrowserView | null;
  projectId: string | null;
  sessionId: string | null;
  /** Fallback when the Browser plugin is off or absent, but the window can still open the built-in browser. */
  onOpenBuiltIn?: () => void;
  /** Optional command runner override for isolated tests; defaults to PluginUiContext.run. */
  onRunCommand?: (commandId: string, argument: string | null) => void;
}) {
  const { t, locale } = useShellLanguage();
  const plugins = useContext(PluginUiContext);
  const [menuOpen, setMenuOpen] = useState(false);
  const [launching, setLaunching] = useState(false);
  const launchTimer = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => {
    setMenuOpen(false);
    setLaunching(false);
    return () => {
      if (launchTimer.current !== null) clearTimeout(launchTimer.current);
      launchTimer.current = null;
    };
  }, [sessionId]);

  const hasDropdown = (browser?.browsers.length ?? 0) > 1;
  useEffect(() => { if (!hasDropdown && menuOpen) setMenuOpen(false); }, [hasDropdown, menuOpen]);

  if (!browser) {
    if (!onOpenBuiltIn) return null;
    const label = t("Open the built-in browser beside this session");
    return <span className="composer-browser-split" role="group" aria-label={t("Browser")}>
      <Button variant="minimal" size="small" className="composer-browser-button" title={label} aria-label={label} onClick={onOpenBuiltIn}>
        <AppIcon name="globe" size={14} />
      </Button>
    </span>;
  }

  const dispatch = (argument: string | null) => {
    if (launchTimer.current !== null) clearTimeout(launchTimer.current);
    setLaunching(true);
    launchTimer.current = setTimeout(() => { launchTimer.current = null; setLaunching(false); }, 400);
    if (onRunCommand) {
      onRunCommand(browser.commandId, argument);
    } else {
      plugins.run(browser.commandId, { projectId, sessionId, argument });
    }
  };

  const isActive = browser.activeBrowserId !== null;
  const activeName = browser.activeBrowserName ? pluginShortText(locale, browser.activeBrowserName, true) : null;
  const defaultName = browser.defaultBrowserName ? pluginShortText(locale, browser.defaultBrowserName, true) : null;
  const tabsText = browser.isOpen
    ? (browser.pageCount === 1 ? t("1 tab") : t("{count} tabs", { count: browser.pageCount }))
    : t("closed");
  const profileText = browser.profile ? pluginShortText(locale, browser.profile, true) : null;
  const summary = isActive ? [activeName, profileText, tabsText].filter(Boolean).join(" · ") : null;

  const ariaLabel = isActive && summary
    ? t("Browser: {summary}", { summary })
    : defaultName ? t("Launch {browser}", { browser: defaultName }) : t("Launch browser");

  const actionHint = isActive
    ? (browser.isOpen && activeName ? t("Bring {browser} to the front", { browser: activeName })
      : activeName ? t("Launch {browser}", { browser: activeName }) : t("Launch browser"))
    : null;
  const title = isActive && summary && actionHint
    ? `${t("Browser: {summary}", { summary })}\n${actionHint}`
    : ariaLabel;

  const tone = isActive ? browser.tone ?? "info" : undefined;

  const menu = hasDropdown ? <Menu role="listbox" aria-label={t("Browsers")} onKeyDown={moveMenuOptionFocus}>
    {browser.browsers.map(option => {
      const optionActive = isActive && option.id.toLowerCase() === browser.activeBrowserId!.toLowerCase();
      const optionDefault = !isActive && browser.defaultBrowserId !== null && option.id.toLowerCase() === browser.defaultBrowserId.toLowerCase();
      const selected = optionActive || optionDefault;
      const optionName = pluginShortText(locale, option.name, true);
      return <MenuItem
        key={option.id}
        roleStructure="listoption"
        selected={selected}
        icon={<AppIcon name="globe" size={14} />}
        text={optionName}
        labelElement={optionActive
          ? <span className="composer-browser-menu-state" data-tone={tone}>
              <span>{tabsText}</span>
              <span className="composer-plugin-status-dot" aria-hidden="true" />
            </span>
          : optionDefault ? <span className="composer-browser-menu-default">{t("Default")}</span> : undefined}
        onClick={() => { setMenuOpen(false); dispatch(option.id); }} />;
    })}
  </Menu> : null;

  return <span className="composer-browser-split" role="group" aria-label={t("Browser")}
    data-split={hasDropdown ? "true" : undefined} data-active={isActive ? "true" : undefined} data-tone={tone}>
    <Button variant="minimal" size="small" className="composer-browser-button" data-tone={tone}
      aria-label={ariaLabel} title={title} aria-busy={launching || undefined}
      onClick={() => dispatch(null)}>
      <AppIcon name="globe" size={14} />
      {isActive && <span className="composer-plugin-status-dot" aria-hidden="true" />}
    </Button>
    {menu && <PopoverNext placement="top-end" popupKind={PopupKind.LISTBOX} isOpen={menuOpen} onInteraction={setMenuOpen}
      popoverClassName="composer-browser-popover" content={menu}
      onOpened={popover => (popover.querySelector<HTMLElement>("[role=option][aria-selected=true] > .bp6-menu-item")
        ?? popover.querySelector<HTMLElement>("[role=option] > .bp6-menu-item"))?.focus()}>
      <Button variant="minimal" size="small" className="composer-browser-caret" data-tone={tone}
        aria-label={t("Choose browser")} title={t("Choose browser")} aria-haspopup="listbox" aria-expanded={menuOpen}
        onKeyDown={event => {
          if (event.key === "ArrowDown" || event.key === "ArrowUp") {
            event.preventDefault();
            setMenuOpen(true);
          }
        }}
        icon={<AppIcon name="chevronDown" size={12} />} />
    </PopoverNext>}
  </span>;
}
