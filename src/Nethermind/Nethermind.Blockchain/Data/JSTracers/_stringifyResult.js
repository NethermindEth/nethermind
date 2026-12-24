// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

(function () {
    'use strict';
    const stringify = JSON.stringify;
    const keys = Object.keys;
    const create = Object.create;
    const isArray = Array.isArray;
    const apply = Reflect.apply;
    const toString = String;
    const floor = Math.floor;
    const WeakSetConstructor = WeakSet;
    const has = Function.prototype.call.bind(WeakSet.prototype.has);
    const add = Function.prototype.call.bind(WeakSet.prototype.add);
    const remove = Function.prototype.call.bind(WeakSet.prototype.delete);
    const emptyPropertyList = [];
    // Text is handed to the sink in chunks so that a capped sink stops rendering early.
    const chunkLength = 16384;

    function prepare(holder, key) {
        let item = holder[key];
        if (item !== null && (typeof item === 'object' || typeof item === 'function' || typeof item === 'bigint')) {
            const toJSON = item.toJSON;
            if (typeof toJSON === 'function') item = apply(toJSON, item, [key]);
        }
        return item;
    }

    return function (value, maxDepth, sink) {
        const frames = create(null);
        const active = new WeakSetConstructor();
        let depth = 0;
        let output = '';
        let holder = create(null);
        holder[''] = value;
        let key = '';
        let wrapped;
        const wrapper = { toJSON: function () { return wrapped; } };
        for (;;) {
            const item = prepare(holder, key);
            const omitted = item === undefined || typeof item === 'function' || typeof item === 'symbol';
            if (omitted) {
                if (!depth || frames[depth - 1].array) output += 'null';
            } else {
                // The wrapper avoids a second toJSON call; the empty key list lets native stringify
                // recognize boxed primitives without enumerating ordinary objects.
                let primitiveJson;
                if (typeof item === 'bigint' || (item !== null && typeof item === 'object' && !isArray(item))) {
                    wrapped = item;
                    primitiveJson = stringify(wrapper, emptyPropertyList);
                }
                if (depth && !frames[depth - 1].array) {
                    const parent = frames[depth - 1];
                    if (!parent.first) output += ',';
                    parent.first = false;
                    output += stringify(key) + ':';
                }
                if (item !== null && typeof item === 'object' && (primitiveJson === undefined || primitiveJson === '{}')) {
                    if (depth >= maxDepth || has(active, item)) {
                        sink(null);
                        throw null;
                    }
                    add(active, item);
                    const array = isArray(item);
                    const names = array ? null : keys(item);
                    let length = array ? floor(+item.length) : names.length;
                    if (!(length > 0)) length = 0;
                    if (length > 9007199254740991) length = 9007199254740991;
                    frames[depth++] = { object: item, array: array, names: names, length: length, index: 0, first: true };
                    output += array ? '[' : '{';
                } else {
                    output += primitiveJson === undefined ? stringify(item) : primitiveJson;
                }
            }
            while (depth) {
                const frame = frames[depth - 1];
                if (frame.index < frame.length) {
                    holder = frame.object;
                    if (frame.array) {
                        if (frame.index) output += ',';
                        key = toString(frame.index++);
                    } else {
                        key = frame.names[frame.index++];
                    }
                    break;
                }
                output += frame.array ? ']' : '}';
                remove(active, frame.object);
                delete frames[--depth];
            }
            if (!depth) {
                if (output.length) sink(output);
                return;
            }
            if (output.length >= chunkLength) {
                sink(output);
                output = '';
            }
        }
    };
})()
