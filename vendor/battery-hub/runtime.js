// USB Checker's runtime for Battery Hub's HID drivers (github.com/battery-hub/battery-hub, MIT).
// The drivers are Battery Hub's own files, unchanged, in bundle.js. This file stands in for what
// they need from Node and node-hid: require, the session module (HID handles), setTimeout,
// child_process and path. The app gives it a host object, __host, whose calls block:
//   open(path) -> handle        read(handle, ms) -> [bytes] ([] on timeout)
//   write(handle, [bytes])      sendFeature(handle, [bytes])      getFeature(handle, id, length) -> [bytes]
//   sleep(ms)
// Each call throws an Error with node-hid's message when the device refuses it.
var __modules = {};
var __cache = {};

function __define(name, factory) { __modules[name] = factory; }

function __resolve(from, spec) {
  if (spec[0] !== '.') return spec;
  var parts = from.split('/'); parts.pop();
  spec.split('/').forEach(function (p) {
    if (p === '..') parts.pop(); else if (p !== '.') parts.push(p);
  });
  return parts.join('/').replace(/\.js$/, '');
}

function __require(from, spec) {
  var name = __resolve(from, spec);
  if (__cache[name]) return __cache[name].exports;
  var factory = __modules[name];
  if (!factory) throw new Error('module not found: ' + name);
  var module = { exports: {} };
  __cache[name] = module;
  factory(module, module.exports, function (s) { return __require(name, s); });
  return module.exports;
}

var setTimeout = function (fn, ms) {
  var args = Array.prototype.slice.call(arguments, 2);
  __host.sleep(ms || 0);
  fn.apply(null, args);
  return 0;
};
var clearTimeout = function () {};
var __dirname = '.';
var Buffer = { from: function () { return []; } };
var console = { log: function () {}, warn: function () {}, error: function () {} };

__define('path', function (module) {
  module.exports = { join: function () { return Array.prototype.join.call(arguments, '/'); } };
});
// Battery Hub runs a few PowerShell helpers (serial ports, control transfers). Not here: they fail.
__define('child_process', function (module) {
  module.exports = {
    execFile: function () {
      var cb = arguments[arguments.length - 1];
      if (typeof cb === 'function') cb(new Error('not available'), '', '');
    },
  };
});
__define('identity', function (module) {
  module.exports = { address: function (hex) { return String(hex).toLowerCase(); } };
});
__define('catalog', function (module) {
  function findChannel(d, usagePage, usage) {
    var onPage = d.channels.filter(function (c) { return c.usagePage === usagePage; });
    return onPage.find(function (c) { return c.usage === usage; }) || onPage[0];
  }
  module.exports = { findChannel: findChannel, fallbackName: function () { return 'Unknown device'; } };
});
__define('session', function (module) {
  var devs = {};
  function makeDev(path) {
    var h = __host.open(path);
    return {
      write: async function (b) { return __host.write(h, Array.from(b)); },
      sendFeatureReport: async function (b) { return __host.sendFeature(h, Array.from(b)); },
      getFeatureReport: async function (id, len) { return __host.getFeature(h, id, len); },
      read: async function (ms) { return __host.read(h, ms || 0); },
      close: async function () {},
    };
  }
  function acquire(path) {
    try {
      if (!devs[path]) devs[path] = makeDev(path);
      return Promise.resolve(devs[path]);
    } catch (e) { return Promise.reject(e); }
  }
  async function read(path, dev, ms) { return dev.read(ms); }
  async function readQueued(path, dev) {
    var frames = [];
    while (frames.length < 64) {
      var f = await dev.read(0);
      if (f.length === 0) break;
      frames.push(f);
    }
    return frames;
  }
  async function write(path, dev, bytes) { return dev.write(bytes); }
  async function getFeatureReport(path, dev, id, len) { return dev.getFeatureReport(id, len); }
  async function sendFeatureReport(path, dev, bytes) { return dev.sendFeatureReport(bytes); }
  function serialize(key, fn) { return Promise.resolve().then(fn); }
  module.exports = { acquire: acquire, read: read, readQueued: readQueued, write: write,
    getFeatureReport: getFeatureReport, sendFeatureReport: sendFeatureReport, serialize: serialize };
});

// What the app calls. A logical device is { vendorId, productId, product, channels: [{ path, usagePage, usage, interface }] }.
// Logitech HID++ mice and keyboards are read by the app itself, so the hidpp driver is left out.
var BatteryHub = {
  detect: function (d) {
    var drivers = __require('', './drivers/index');
    var driver = drivers.detectDriver(d);
    return driver && driver.id !== 'hidpp' ? driver.id : null;
  },
  read: function (d, id) {
    var drivers = __require('', './drivers/index');
    return drivers.driverById(id).readBattery(d);
  },
  // Runs read and stores the outcome, for hosts that can't wait on a promise themselves.
  run: function (d, id) {
    BatteryHub.result = null;
    BatteryHub.error = null;
    BatteryHub.read(d, id).then(function (r) { BatteryHub.result = r; },
      function (e) { BatteryHub.error = String((e && e.message) || e); });
  },
};
