// klive-fp-patch.js against a fake canvas: node fp-patch.test.cjs
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname,
  '../../../Omnipotent/Services/Demiurge/Containers/klive-fp-patch.js'), 'utf8');

class CanvasRenderingContext2D {
  constructor(canvas) { this.canvas = canvas; }
  getContextAttributes() { return { colorSpace: 'srgb' }; }
  getImageData() { return { data: Uint8ClampedArray.from(this.canvas.pixels) }; }
  putImageData(image) { this.canvas.pixels = Uint8ClampedArray.from(image.data); }
  drawImage(from) { this.canvas.pixels = Uint8ClampedArray.from(from.pixels); }
}
class HTMLCanvasElement {
  constructor() { this.width = 40; this.height = 40; this.pixels = new Uint8ClampedArray(6400).fill(100); this.context = null; }
  getContext(type) {
    if (!this.context) this.context = type === '2d' ? new CanvasRenderingContext2D(this) : { type };
    return (this.context instanceof CanvasRenderingContext2D) === (type === '2d') ? this.context : null;
  }
  toDataURL() { return Buffer.from(this.pixels).toString('hex'); }
  toBlob(done) { done(Buffer.from(this.pixels).toString('hex')); }
}
const world = { CanvasRenderingContext2D, HTMLCanvasElement, Navigator: class {}, __KFP__: { cnv: 7 },
  document: { createElement: () => new HTMLCanvasElement() } };
world.self = world;
vm.runInNewContext(source, world);

const canvas = new HTMLCanvasElement();
canvas.getContext('2d');
const before = canvas.toDataURL.call(canvas), raw = Buffer.from(canvas.pixels).toString('hex');
assert.notEqual(before, raw, 'the export carries the persona noise');
assert.equal(canvas.toDataURL(), before, 'two exports hash the same');
canvas.toBlob(blob => assert.equal(blob, before));
assert.equal(Buffer.from(canvas.pixels).toString('hex'), raw, 'the page canvas is not written to');

const fresh = new HTMLCanvasElement();
fresh.toDataURL();
assert.equal(fresh.context, null, 'exporting a fresh canvas gives it no context');
assert.ok(fresh.getContext('webgl'));
console.log('ok');
