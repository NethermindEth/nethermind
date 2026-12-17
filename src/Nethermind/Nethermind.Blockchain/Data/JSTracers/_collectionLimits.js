// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// A built-in call does not check for the trace timeout until it returns, and V8 cannot recover when one call
// grows a table past its fixed capacity, for example new Array(5e8).fill(0).
// These wrappers refuse such calls before they reach V8, so only the trace fails.
// A built-in reads the length of its receiver once, so a guard can trust a length only where script cannot change
// what the built-in reads: strings, arrays that are not proxies, the internal length of typed arrays and a length
// that is a number in a data property. Other receivers are copied in script, and built-ins that read more than one
// input run in script.
// Syntax such as spread ([...a], f(...a)) and for-in builds its list in V8 without a call that script can replace,
// so these wrappers do not cover it.
// The script evaluates to a function that installs the wrappers with the limits the node configures.
(function (maxLength, maxJsonLength) {
    'use strict';
    // The default comparator converts every element to a string, which makes sort the slowest call per element.
    const maxSortLength = Math.min(maxLength, 1 << 16);
    const apply = Reflect.apply;
    const construct = Reflect.construct;
    const defineProperty = Object.defineProperty;
    const getOwnPropertyDescriptor = Object.getOwnPropertyDescriptor;
    const getPrototypeOf = Object.getPrototypeOf;
    const setPrototypeOf = Object.setPrototypeOf;
    const hasOwn = Object.hasOwn;
    const ownKeys = Reflect.ownKeys;
    const isArray = Array.isArray;
    const floor = Math.floor;
    const toString = String;
    const ObjectConstructor = Object;
    const ArrayConstructor = Array;
    const RangeErrorConstructor = RangeError;
    const TypeErrorConstructor = TypeError;
    const iteratorSymbol = Symbol.iterator;
    const spreadableSymbol = Symbol.isConcatSpreadable;
    const typedArrayPrototype = getPrototypeOf(Uint8Array.prototype);
    const typedArrayLength = getOwnPropertyDescriptor(typedArrayPrototype, 'length').get;
    const stringValueOf = String.prototype.valueOf;
    const isView = ArrayBuffer.isView;

    // A proxy is the only object that can be an array and still run script when a built-in reads its length, and
    // script cannot tell a proxy from its target, so the constructors record every proxy they create. A proxy
    // forwards own-key enumeration to its target, so the record keeps the target for the guards to measure.
    const proxyTargets = new WeakMap();
    const isProxy = Function.prototype.call.bind(WeakMap.prototype.has, proxyTargets);
    const proxyTarget = Function.prototype.call.bind(WeakMap.prototype.get, proxyTargets);
    const addProxy = Function.prototype.call.bind(WeakMap.prototype.set, proxyTargets);
    const ProxyConstructor = Proxy;
    const revocable = Proxy.revocable;
    const ProxyWrapper = function Proxy(target, handler) {
        if (new.target === undefined) throw new TypeErrorConstructor('Proxy constructor requires new');
        const proxy = new ProxyConstructor(target, handler);
        addProxy(proxy, target);
        return proxy;
    };
    defineProperty(ProxyWrapper, 'revocable', {
        value: {
            revocable(target, handler) {
                const result = revocable(target, handler);
                addProxy(result.proxy, target);
                return result;
            }
        }.revocable,
        writable: true,
        enumerable: false,
        configurable: true
    });
    ProxyWrapper.prototype = undefined;
    defineProperty(globalThis, 'Proxy', { value: ProxyWrapper, writable: true, enumerable: false, configurable: true });

    function isPlainArray(value) {
        return isArray(value) && !isProxy(value);
    }

    function check(length, max) {
        if (length > max) throw new RangeErrorConstructor('Length ' + length + ' exceeds the tracer limit of ' + max);
    }

    function toLength(value) {
        const length = +value;
        return length > 0 ? (length < 9007199254740991 ? floor(length) : 9007199254740991) : 0;
    }

    function typedLength(value) {
        // A DataView has no elements.
        try {
            return apply(typedArrayLength, value, []);
        } catch (e) {
            return 0;
        }
    }

    function stringObjectLength(value) {
        try {
            return apply(stringValueOf, value, []).length;
        } catch (e) {
            return -1;
        }
    }

    // The number of own keys a built-in like Object.keys creates beyond those script added one by one.
    function elementCount(value) {
        if (typeof value === 'string') return value.length;
        if (value === null || typeof value !== 'object') return 0;
        while (isProxy(value)) value = proxyTarget(value);
        if (isArray(value)) return value.length;
        if (isView(value)) return typedLength(value);
        const length = stringObjectLength(value);
        return length > 0 ? length : 0;
    }

    function define(target, index, value) {
        defineProperty(target, index, { value: value, writable: true, enumerable: true, configurable: true });
    }

    // Reads the length once, so the copy holds what the guard checked; holes stay holes.
    function copyOf(source, max) {
        const length = toLength(source.length);
        check(length, max);
        const copy = [];
        copy.length = length;
        for (let i = 0; i < length; i++) {
            if (i in source) define(copy, i, source[i]);
        }
        return copy;
    }

    // The length a built-in reads from an object, or -1 when reading it can run script: a getter, a proxy or a
    // valueOf. A built-in reads the length before it runs any script, so the guard can trust a plain data value.
    function plainLength(target) {
        for (let o = target; o !== null; o = getPrototypeOf(o)) {
            if (isProxy(o)) return -1;
            const descriptor = getOwnPropertyDescriptor(o, 'length');
            if (descriptor === undefined) continue;
            if (!hasOwn(descriptor, 'value')) return -1;
            const value = descriptor.value;
            return typeof value === 'number' || value === undefined ? toLength(value) : -1;
        }
        return 0;
    }

    function writeBack(target, copy, oldLength) {
        const length = copy.length;
        for (let i = 0; i < length; i++) {
            if (i in copy) target[i] = copy[i];
            else delete target[i];
        }
        for (let i = length; i < oldLength; i++) delete target[i];
        if (length !== oldLength) target.length = length;
    }

    function replace(owner, key, implementation) {
        const descriptor = getOwnPropertyDescriptor(owner, key);
        if (descriptor === undefined || typeof descriptor.value !== 'function') return;
        defineProperty(implementation, 'length', { value: descriptor.value.length });
        defineProperty(implementation, 'name', { value: descriptor.value.name });
        descriptor.value = implementation;
        defineProperty(owner, key, descriptor);
    }

    // call(original, self, args) runs in place of the built-in.
    function wrap(owner, key, call) {
        const descriptor = getOwnPropertyDescriptor(owner, key);
        if (descriptor === undefined || typeof descriptor.value !== 'function') return;
        const original = descriptor.value;
        // A method has no prototype and cannot be constructed, as the built-ins it replaces.
        replace(owner, key, { [key](...args) { return call(original, this, args); } }[key]);
    }

    function arrayMethod(max, mutates) {
        return function (original, self, args) {
            if (self === null || self === undefined) return apply(original, self, args);
            if (typeof self === 'string' || isPlainArray(self)) {
                check(self.length, max);
                return apply(original, self, args);
            }
            const target = ObjectConstructor(self);
            // The built-in gets the original receiver, so callbacks see it and its element reads as usual.
            const length = plainLength(target);
            if (length >= 0) {
                check(length, max);
                return apply(original, self, args);
            }
            const copy = copyOf(target, max);
            const oldLength = copy.length;
            const result = apply(original, copy, args);
            if (mutates) writeBack(target, copy, oldLength);
            return result === copy ? target : result;
        };
    }

    const readArray = arrayMethod(maxLength, false);
    const writeArray = arrayMethod(maxLength, true);
    const mutating = ['copyWithin', 'fill', 'reverse', 'shift', 'splice', 'unshift'];
    // Iterators are created in constant time and advance one step per call, between which the timeout applies.
    // push, pop and at touch a number of elements that does not depend on the length. The methods after them get
    // their own guards below.
    const unguarded = ['constructor', 'keys', 'values', 'entries', 'push', 'pop', 'at', iteratorSymbol,
        'sort', 'toSorted', 'concat', 'flat', 'flatMap'];
    const arrayKeys = ownKeys(Array.prototype);
    for (let i = 0; i < arrayKeys.length; i++) {
        const key = arrayKeys[i];
        if (unguarded.indexOf(key) < 0) wrap(Array.prototype, key, mutating.indexOf(key) < 0 ? readArray : writeArray);
    }
    wrap(Array.prototype, 'sort', arrayMethod(maxSortLength, true));
    wrap(Array.prototype, 'toSorted', arrayMethod(maxSortLength, false));

    function toObject(self) {
        if (self === null || self === undefined) throw new TypeErrorConstructor('Array.prototype method called on null or undefined');
        return ObjectConstructor(self);
    }

    // Appends the elements of an array, or the value itself, and returns the new count.
    function append(target, count, value, spread) {
        if (!spread) {
            check(count + 1, maxLength);
            define(target, count, value);
            return count + 1;
        }
        const length = toLength(value.length);
        check(count + length, maxLength);
        for (let i = 0; i < length; i++, count++) {
            if (i in value) define(target, count, value[i]);
        }
        return count;
    }

    // The built-ins below read the length of each input when they reach it, after a getter of an earlier input may
    // have changed it, so they run in script, where the timeout applies between elements.
    replace(Array.prototype, 'concat', {
        concat(...items) {
            const self = toObject(this);
            const result = [];
            let count = append(result, 0, self, isSpreadable(self));
            for (let i = 0; i < items.length; i++) count = append(result, count, items[i], isSpreadable(items[i]));
            result.length = count;
            return result;
        }
    }.concat);

    function isSpreadable(value) {
        if (value === null || (typeof value !== 'object' && typeof value !== 'function')) return false;
        const spreadable = value[spreadableSymbol];
        return spreadable !== undefined ? !!spreadable : isArray(value);
    }

    function flatten(target, count, source, depth) {
        const length = toLength(source.length);
        check(length, maxLength);
        for (let i = 0; i < length; i++) {
            if (!(i in source)) continue;
            const element = source[i];
            count = depth > 0 && isArray(element) ? flatten(target, count, element, depth - 1) : append(target, count, element, false);
        }
        return count;
    }

    replace(Array.prototype, 'flat', {
        flat(depth) {
            const source = toObject(this);
            const levels = depth === undefined ? 1 : floor(+depth);
            const result = [];
            result.length = flatten(result, 0, source, levels > 0 ? levels : 0);
            return result;
        }
    }.flat);

    replace(Array.prototype, 'flatMap', {
        flatMap(callback, thisArg) {
            const source = toObject(this);
            if (typeof callback !== 'function') throw new TypeErrorConstructor('flatMap callback is not a function');
            const length = toLength(source.length);
            check(length, maxLength);
            const result = [];
            let count = 0;
            for (let i = 0; i < length; i++) {
                if (!(i in source)) continue;
                const mapped = apply(callback, thisArg, [source[i], i, source]);
                count = isArray(mapped) ? flatten(result, count, mapped, 0) : append(result, count, mapped, false);
            }
            result.length = count;
            return result;
        }
    }.flatMap);

    // Collects the items in script, as Array.from on a growing array or an iterator would grow its result in V8.
    wrap(Array, 'from', function (original, self, args) {
        const items = args[0];
        if (items === null || items === undefined) return apply(original, self, args);
        const mapFn = args[1];
        if (mapFn !== undefined && typeof mapFn !== 'function') throw new TypeErrorConstructor('Array.from mapFn is not a function');
        const toArray = self === ArrayConstructor;
        const list = collect(items, mapFn, args[2], !toArray);
        return toArray ? list : apply(original, self, [list]);
    });

    // Hides the iterator of a list, so a built-in reads the list as an array-like.
    function nonIterable(list) {
        defineProperty(list, iteratorSymbol, { value: undefined });
        return list;
    }

    // Reads the items as Array.from does. When hideArrayLike is set, the list of array-like items is not iterable, so
    // a constructor that gets it receives the length, as it would from the items.
    function collect(items, mapFn, thisArg, hideArrayLike) {
        const list = [];
        // Maps each value when it is read, as the built-in does.
        const add = function (value) {
            const index = list.length;
            check(index + 1, maxLength);
            define(list, index, mapFn === undefined ? value : apply(mapFn, thisArg, [value, index]));
        };
        const iterate = items[iteratorSymbol];
        if (iterate === undefined || iterate === null) {
            const source = ObjectConstructor(items);
            const length = toLength(source.length);
            check(length, maxLength);
            for (let i = 0; i < length; i++) add(source[i]);
            if (hideArrayLike) nonIterable(list);
        } else {
            if (typeof iterate !== 'function') throw new TypeErrorConstructor('Array.from items are not iterable');
            const iterator = apply(iterate, items, []);
            // for...of closes the iterator when add or the mapper throws, as the built-in does.
            for (const value of { [iteratorSymbol]: () => iterator }) add(value);
        }
        return list;
    }

    function firstArgumentCount(original, self, args) {
        check(elementCount(args[0]), maxLength);
        return apply(original, self, args);
    }

    const objectKeys = ['keys', 'values', 'entries', 'getOwnPropertyNames', 'getOwnPropertyDescriptors'];
    for (let i = 0; i < objectKeys.length; i++) wrap(Object, objectKeys[i], firstArgumentCount);
    wrap(Reflect, 'ownKeys', firstArgumentCount);
    wrap(Object, 'assign', function (original, self, args) {
        for (let i = 1; i < args.length; i++) check(elementCount(args[i]), maxLength);
        return apply(original, self, args);
    });

    // Converts the receiver once, so a toString that returns a longer string on a later call cannot pass the check.
    function stringReceiver(original, self, args) {
        // The built-in throws its own TypeError for null and undefined.
        if (self === null || self === undefined) return apply(original, self, args);
        const text = toString(self);
        check(text.length, maxLength);
        return apply(original, text, args);
    }

    function stringArgument(original, self, args) {
        if (args.length > 0) {
            args[0] = toString(args[0]);
            check(args[0].length, maxLength);
        }
        return apply(original, self, args);
    }

    const stringKeys = ['split', 'match', 'matchAll', 'replace', 'replaceAll'];
    for (let i = 0; i < stringKeys.length; i++) wrap(String.prototype, stringKeys[i], stringReceiver);
    const regExpKeys = [Symbol.split, Symbol.match, Symbol.matchAll, Symbol.replace];
    for (let i = 0; i < regExpKeys.length; i++) wrap(RegExp.prototype, regExpKeys[i], stringArgument);

    // JSON.parse builds each array and object in one call. The text length bounds their size far below the capacity
    // where V8 ends the process, and leaves room for the large results that tracers parse.
    wrap(JSON, 'parse', function (original, self, args) {
        // The built-in throws its own TypeError for a symbol.
        if (args.length > 0 && typeof args[0] !== 'symbol') {
            args[0] = toString(args[0]);
            check(args[0].length, maxJsonLength);
        }
        return apply(original, self, args);
    });

    // The typed array built-ins run at memory speed, and the runtime caps ArrayBuffer memory, except where they read
    // a source that is not a typed array or a buffer one property at a time.
    function typedReceiver(original, self, args) {
        check(typedLength(self), maxLength);
        return apply(original, self, args);
    }

    const typedKeys = ['sort', 'toSorted', 'join', 'toLocaleString'];
    for (let i = 0; i < typedKeys.length; i++) wrap(typedArrayPrototype, typedKeys[i], typedReceiver);

    const typedArrayTag = getOwnPropertyDescriptor(typedArrayPrototype, Symbol.toStringTag).get;
    const bufferLengths = [getOwnPropertyDescriptor(ArrayBuffer.prototype, 'byteLength').get];
    if (typeof SharedArrayBuffer === 'function') bufferLengths.push(getOwnPropertyDescriptor(SharedArrayBuffer.prototype, 'byteLength').get);

    function isBuffer(value) {
        for (let i = 0; i < bufferLengths.length; i++) {
            try {
                apply(bufferLengths[i], value, []);
                return true;
            } catch (e) {
            }
        }
        return false;
    }

    // True when a typed array built-in reads the object as a list of elements.
    function isElementObject(value) {
        return value !== null && (typeof value === 'object' || typeof value === 'function') &&
            apply(typedArrayTag, value, []) === undefined && !isBuffer(value);
    }

    // CreateListFromArrayLike and TypedArray.prototype.set read an array-like in one call, so one that is not a plain
    // array is copied in script first.
    function arrayLike(list) {
        if (isPlainArray(list)) {
            check(list.length, maxLength);
            return list;
        }
        const source = ObjectConstructor(list);
        const length = toLength(source.length);
        check(length, maxLength);
        const copy = [];
        for (let i = 0; i < length; i++) define(copy, i, source[i]);
        return copy;
    }

    const typedArrayConstructor = getPrototypeOf(Uint8Array);
    wrap(typedArrayConstructor, 'from', function (original, self, args) {
        const source = args[0];
        if (typeof source !== 'string' && !isElementObject(source)) return apply(original, self, args);
        const mapFn = args[1];
        if (mapFn !== undefined && typeof mapFn !== 'function') throw new TypeErrorConstructor('TypedArray.from mapFn is not a function');
        return apply(original, self, [nonIterable(collect(source, mapFn, args[2], false))]);
    });
    wrap(typedArrayPrototype, 'set', function (original, self, args) {
        if (typeof args[0] === 'string' || isElementObject(args[0])) args[0] = arrayLike(args[0]);
        return apply(original, self, args);
    });

    // A constructor cannot be wrapped in place, so each typed array constructor is replaced, prototype links included.
    const globalKeys = ownKeys(globalThis);
    for (let i = 0; i < globalKeys.length; i++) {
        const name = globalKeys[i];
        const descriptor = getOwnPropertyDescriptor(globalThis, name);
        const original = descriptor.value;
        if (typeof original !== 'function' || getPrototypeOf(original) !== typedArrayConstructor) continue;
        const typed = {
            [name]: function (...args) {
                if (new.target === undefined) throw new TypeErrorConstructor('Constructor ' + name + " requires 'new'");
                if (isElementObject(args[0])) args[0] = nonIterable(collect(args[0], undefined, undefined, false));
                return construct(original, args, new.target);
            }
        }[name];
        const keys = ownKeys(original);
        for (let k = 0; k < keys.length; k++) {
            if (keys[k] !== 'name') defineProperty(typed, keys[k], getOwnPropertyDescriptor(original, keys[k]));
        }
        setPrototypeOf(typed, typedArrayConstructor);
        defineProperty(original.prototype, 'constructor', { value: typed });
        descriptor.value = typed;
        defineProperty(globalThis, name, descriptor);
    }

    function argumentList(index) {
        return function (original, self, args) {
            const list = args[index];
            if (list !== null && (typeof list === 'object' || typeof list === 'function')) args[index] = arrayLike(list);
            return apply(original, self, args);
        };
    }

    wrap(Function.prototype, 'apply', argumentList(1));
    wrap(Reflect, 'apply', argumentList(2));
    wrap(Reflect, 'construct', argumentList(1));

    if (typeof Iterator === 'function') {
        // Collected in script, so the timeout and the heap limit apply between elements.
        replace(Iterator.prototype, 'toArray', {
            toArray() {
                const step = this.next;
                const items = [];
                for (;;) {
                    const result = apply(step, this, []);
                    if (result === null || (typeof result !== 'object' && typeof result !== 'function'))
                        throw new TypeErrorConstructor('Iterator result is not an object');
                    if (result.done) break;
                    check(items.length + 1, maxLength);
                    define(items, items.length, result.value);
                }
                return items;
            }
        }.toArray);
    }
})
