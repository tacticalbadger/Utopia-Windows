// The script of the fixture's page, loaded from the extension's own folder.
const api = acquireVsCodeApi();
const seen = api.getState() || { opened: 0 };
seen.opened += 1;
api.setState(seen);
window.fixture = { opened: seen.opened, received: [], secure: window.isSecureContext };
addEventListener('message', (event) => {
  // A flood is answered briefly and kept as state, as a chat keeps its conversation.
  if (event.data && event.data.type === 'flood') {
    const kept = event.data.number % 4 === 0;
    if (kept) api.setState({ opened: seen.opened, conversation: event.data.body });
    api.postMessage({ type: 'flooded', number: event.data.number, of: event.data.of, last: event.data.last, kept, heard: event.data.body.length });
    return;
  }
  window.fixture.received.push(event.data);
  document.getElementById('said').textContent = `The extension said: ${event.data.text}`;
  api.postMessage({ type: 'echo', text: event.data.text, bytes: event.data.bytes });
});
api.postMessage({ type: 'hello', opened: seen.opened, bytes: new Uint8Array([1, 2, 255]) });
