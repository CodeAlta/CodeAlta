import assert from "node:assert/strict";
import test from "node:test";
import { changedSettings, draftOf, fieldsOf, readMobileSettings, readPort, type MobileSettingsView } from "./model";

const answer: MobileSettingsView = {
  providers: [{ id: "tailscale", name: "Tailscale", description: "", publicPort: true }, { id: "devtunnel", name: "Dev Tunnels", description: "", publicPort: false }], provider: { id: "tailscale", state: "serving", detail: "Tailscale serves it" }, port: 2584, httpsPort: 2584,
  address: "https://desk.tail1234.ts.net:2584", server: "listening", serverDetail: null, error: null,
};

test("the settings of the plugin are read for what they say, and anything else is no settings", () => {
  assert.deepEqual(readMobileSettings(answer), answer);
  assert.deepEqual(readMobileSettings({ ...answer, address: null, serverDetail: "", error: "" }), { ...answer, address: null, serverDetail: null, error: null }, "an empty text is no text");
  assert.equal(readMobileSettings({ ...answer, address: "http://desk:2584" })?.address, null, "the address of the view is HTTPS");
  assert.deepEqual(readMobileSettings({ ...answer, providers: undefined })?.providers.map(network => network.id), ["tailscale"], "without a list, the provider of now");
  assert.equal(readMobileSettings({ ...answer, error: "The port on this computer must be a number from 1024 to 65535." })?.error, "The port on this computer must be a number from 1024 to 65535.");
  for (const bad of [null, "settings", { ...answer, port: 80 }, { ...answer, httpsPort: 70000 }, { ...answer, port: 2584.5 }, { ...answer, server: 3 }, { ...answer, provider: null },
    { ...answer, provider: { state: "serving", detail: "" } }]) {
    assert.equal(readMobileSettings(bad), null, JSON.stringify(bad));
  }
});

test("other machines require an explicit opt-in, including for phones already connected", () => {
  assert.equal(readMobileSettings({ ...answer, hasOtherMachines: true })?.showOtherMachines, false);
  assert.equal(readMobileSettings({ ...answer, hasOtherMachines: true, showOtherMachines: true })?.showOtherMachines, true);
  assert.equal(readMobileSettings({ ...answer, hasOtherMachines: false })?.hasOtherMachines, false);
});

test("a port is a whole number from 1024 to 65535, and Apply sends the fields of the provider chosen only when something changes", () => {
  assert.deepEqual(["1024", " 2584 ", "65535"].map(readPort), [1024, 2584, 65535]);
  for (const bad of ["", "1023", "65536", "80", "2584.0", "-2584", "2e3", "abc", "123456"]) assert.equal(readPort(bad), null, bad);
  const fields = draftOf(answer);
  assert.equal(changedSettings(answer, fields), null, "nothing changed");
  assert.deepEqual(changedSettings(answer, { ...fields, port: "2585" }), { provider: "tailscale", port: 2585, httpsPort: 2584 });
  assert.deepEqual(changedSettings(answer, { ...fields, httpsPort: "8443" }), { provider: "tailscale", port: 2584, httpsPort: 8443 });
  assert.equal(changedSettings(answer, { ...fields, port: "80", httpsPort: "8443" }), null, "a field that is not a port sends nothing");
  assert.deepEqual(changedSettings(answer, { ...fields, provider: "devtunnel", httpsPort: "x" }), { provider: "devtunnel", port: 2584 },
    "Dev Tunnels has no port on the tailnet: it is neither checked nor sent");
  assert.equal(changedSettings({ ...answer, provider: { ...answer.provider, id: "devtunnel" } }, { ...fields, provider: "devtunnel" }), null);
  assert.deepEqual([fieldsOf("tailscale"), fieldsOf("devtunnel"), fieldsOf("pigeons")], [["httpsPort"], [], []]);
});
test("own_address_field_is_sent_with_apply", () => {
  const settings = readMobileSettings({ ...answer, ownAddress: null, providers: [...answer.providers, { id: "own-address", name: "My own HTTPS address", description: "", publicPort: false }] })!;
  assert.deepEqual(fieldsOf("own-address", settings.providers), ["ownAddress"]);
  assert.equal(draftOf(settings).ownAddress, "", "nothing was typed yet");
  const chosen = { ...draftOf(settings), provider: "own-address", ownAddress: " https://desk.example:8443 " };
  assert.deepEqual(changedSettings(settings, chosen), { provider: "own-address", port: 2584, ownAddress: "https://desk.example:8443" });
  assert.deepEqual(changedSettings(settings, { ...chosen, provider: "tailscale", port: "2585" }), { provider: "tailscale", port: 2585, httpsPort: 2584 }, "another network leaves the address as the plugin has it");
  assert.equal(changedSettings(settings, { ...chosen, provider: "tailscale" }), null, "an address typed for another network changes nothing");
  const applied = readMobileSettings({ ...settings, provider: { ...settings.provider, id: "own-address" }, ownAddress: "https://desk.example:8443" })!;
  assert.equal(draftOf(applied).ownAddress, "https://desk.example:8443", "the page shows the address again");
  assert.equal(changedSettings(applied, draftOf(applied)), null, "nothing changed");
  assert.deepEqual(changedSettings(applied, { ...draftOf(applied), ownAddress: "https://home.example" }), { provider: "own-address", port: 2584, ownAddress: "https://home.example" });
});
test("a network a plugin brings asks for the port of the network when the plugin says it takes one", () => {
  const settings = readMobileSettings({ ...answer, providers: [...answer.providers, { id: "acme-vpn", name: "Acme VPN", description: "Your Acme VPN.", publicPort: true }, { id: "zt", name: "Zero", publicPort: false }] })!;
  assert.deepEqual(settings.providers.map(network => network.name), ["Tailscale", "Dev Tunnels", "Acme VPN", "Zero"]);
  assert.deepEqual(fieldsOf("acme-vpn", settings.providers), ["httpsPort"]);
  assert.deepEqual(fieldsOf("zt", settings.providers), []);
  assert.deepEqual(changedSettings(settings, { provider: "acme-vpn", port: "2584", httpsPort: "8443" }), { provider: "acme-vpn", port: 2584, httpsPort: 8443 });
});
