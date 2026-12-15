// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// A built-in call does not check for the trace timeout until it returns, and V8 cannot recover when one call
// grows a table past its fixed capacity, for example new Array(5e8).fill(0).
// These wrappers refuse such calls before they reach V8, so only the trace fails.
(function () {
    'use strict';
    const maxLength = 1 << 20;
    // The default comparator converts every element to a string, which makes sort the slowest call per element.
    const maxSortLength = 1 << 16;
    const apply = Reflect.apply;
    const defineProperty = Object.defineProperty;
    const getOwnPropertyDescriptor = Object.getOwnPropertyDescriptor;
    const ownKeys = Reflect.ownKeys;
    const isArray = Array.isArray;
    const toString = String;
    const RangeErrorConstructor = RangeError;
    const typedArrayLength = getOwnPropertyDescriptor(Object.getPrototypeOf(Uint8Array.prototype), 'length').get;
    const isView = ArrayBuffer.isView;

    function check(length, max) {
        if (length > max) throw new RangeErrorConstructor('Length ' + length + ' exceeds the tracer limit of ' + max);
    }

    function lengthOf(value) {
        if (value === null || value === undefined) return 0;
        if (typeof value === 'string') return value.length;
        if (isView(value)) {
            // The prototype getter reads the internal length, which script cannot redefine; a DataView has no elements.
            try {
                return apply(typedArrayLength, value, []);
            } catch (e) {
                return 0;
            }
        }
        const length = +value.length;
        return length > 0 ? length : 0;
    }

    // The guard returns the receiver to call the built-in with and can replace elements of args.
    function wrap(owner, key, guard) {
        const descriptor = getOwnPropertyDescriptor(owner, key);
        if (descriptor === undefined || typeof descriptor.value !== 'function') return;
        const original = descriptor.value;
        // A method has no prototype and cannot be constructed, as the built-ins it replaces.
        const wrapped = { [key](...args) { return apply(original, guard(this, args), args); } }[key];
        defineProperty(wrapped, 'length', { value: original.length });
        descriptor.value = wrapped;
        defineProperty(owner, key, descriptor);
    }

    function receiverLength(max) {
        return function (self) {
            check(lengthOf(self), max);
            return self;
        };
    }

    // Converts the receiver once, so a toString that returns a longer string on a later call cannot pass the check.
    function stringReceiver(self) {
        // The built-in throws its own TypeError for null and undefined.
        if (self === null || self === undefined) return self;
        const text = toString(self);
        check(text.length, maxLength);
        return text;
    }

    function stringArgument(self, args) {
        if (args.length > 0) {
            args[0] = toString(args[0]);
            check(args[0].length, maxLength);
        }
        return self;
    }

    function firstArgumentLength(self, args) {
        check(lengthOf(args[0]), maxLength);
        return self;
    }

    function flattenedLength(array, depth, total) {
        const length = lengthOf(array);
        for (let i = 0; i < length; i++) {
            const element = array[i];
            total = depth > 0 && isArray(element) ? flattenedLength(element, depth - 1, total) : total + 1;
            check(total, maxLength);
        }
        return total;
    }

    const receiverGuard = receiverLength(maxLength);
    // Iterators are created in constant time and advance one step per call, between which the timeout applies.
    // push, pop and at touch one element. The methods after them get their own guards below.
    const unguarded = ['constructor', 'keys', 'values', 'entries', 'push', 'pop', 'at', Symbol.iterator,
        'sort', 'toSorted', 'concat', 'flat', 'flatMap'];
    const arrayKeys = ownKeys(Array.prototype);
    for (let i = 0; i < arrayKeys.length; i++) {
        if (unguarded.indexOf(arrayKeys[i]) < 0) wrap(Array.prototype, arrayKeys[i], receiverGuard);
    }

    const sortGuard = receiverLength(maxSortLength);
    wrap(Array.prototype, 'sort', sortGuard);
    wrap(Array.prototype, 'toSorted', sortGuard);
    wrap(Array.prototype, 'concat', function (self, args) {
        // Counts every argument as spread, so a getter that changes the answer later cannot exceed the limit.
        let total = lengthOf(self);
        for (let i = 0; i < args.length; i++) {
            total += args[i] !== null && typeof args[i] === 'object' ? lengthOf(args[i]) : 1;
            check(total, maxLength);
        }
        return self;
    });
    wrap(Array.prototype, 'flat', function (self, args) {
        check(lengthOf(self), maxLength);
        const depth = args[0] === undefined ? 1 : +args[0];
        flattenedLength(self, depth > 0 ? depth : 0, 0);
        return self;
    });
    wrap(Array.prototype, 'flatMap', function (self, args) {
        check(lengthOf(self), maxLength);
        const callback = args[0];
        if (typeof callback === 'function') {
            let total = 0;
            args[0] = function (value, index, array) {
                const result = apply(callback, this, [value, index, array]);
                total += isArray(result) ? lengthOf(result) : 1;
                check(total, maxLength);
                return result;
            };
        }
        return self;
    });

    wrap(Array, 'from', firstArgumentLength);
    const objectKeys = ['keys', 'values', 'entries', 'getOwnPropertyNames', 'getOwnPropertyDescriptors'];
    for (let i = 0; i < objectKeys.length; i++) wrap(Object, objectKeys[i], firstArgumentLength);
    wrap(Object, 'assign', function (self, args) {
        for (let i = 1; i < args.length; i++) check(lengthOf(args[i]), maxLength);
        return self;
    });

    const stringKeys = ['split', 'match', 'matchAll', 'replace', 'replaceAll'];
    for (let i = 0; i < stringKeys.length; i++) wrap(String.prototype, stringKeys[i], stringReceiver);
    const regExpKeys = [Symbol.split, Symbol.match, Symbol.matchAll, Symbol.replace];
    for (let i = 0; i < regExpKeys.length; i++) wrap(RegExp.prototype, regExpKeys[i], stringArgument);

    if (typeof Iterator === 'function') {
        const descriptor = getOwnPropertyDescriptor(Iterator.prototype, 'toArray');
        if (descriptor !== undefined) {
            // Collected in script, so the timeout and the heap limit apply between elements.
            descriptor.value = {
                toArray() {
                    const step = this.next;
                    const items = [];
                    for (let result = apply(step, this, []); !result.done; result = apply(step, this, [])) {
                        items[items.length] = result.value;
                        check(items.length, maxLength);
                    }
                    return items;
                }
            }.toArray;
            defineProperty(Iterator.prototype, 'toArray', descriptor);
        }
    }
})()
