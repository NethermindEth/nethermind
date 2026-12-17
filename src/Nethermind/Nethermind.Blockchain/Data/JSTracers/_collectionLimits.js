// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// A built-in call does not check for the trace timeout until it returns, and V8 cannot recover when one call
// grows a table past its fixed capacity, for example new Array(5e8).fill(0).
// These wrappers refuse such calls before they reach V8, so only the trace fails.
// A built-in reads the length of its receiver once, so a guard can trust a length only where script cannot change
// what the built-in reads: strings, arrays that are not proxies, the internal length of typed arrays and a length
// that is a number in a data property. For other receivers a proxy checks the length when the built-in reads it,
// forwarding element accesses in their original order.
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
    const setPrototypeOf = Object.setPrototypeOf;
    const arrayPrototype = Array.prototype;
    const getOwnPropertyDescriptor = Object.getOwnPropertyDescriptor;
    const getPrototypeOf = Object.getPrototypeOf;
    const isEnumerable = Function.prototype.call.bind(Object.prototype.propertyIsEnumerable);
    const hasOwn = Object.hasOwn;
    const ownKeys = Reflect.ownKeys;
    const isArray = Array.isArray;
    const floor = Math.floor;
    const toString = String;
    const ObjectConstructor = Object;
    const RangeErrorConstructor = RangeError;
    const TypeErrorConstructor = TypeError;
    const iteratorSymbol = Symbol.iterator;
    const matchSymbol = Symbol.match;
    const toPrimitiveSymbol = Symbol.toPrimitive;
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
    const forgetProxy = Function.prototype.call.bind(WeakMap.prototype.delete, proxyTargets);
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
                const revoke = result.revoke;
                let proxy = result.proxy;
                addProxy(proxy, target);
                result.revoke = () => {
                    if (proxy === undefined) return;
                    forgetProxy(proxy);
                    proxy = undefined;
                    revoke();
                };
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
        // A boxed string's length is always non-enumerable. Skip the throwing brand check for trace records.
        if (!hasOwn(value, 'length') || isEnumerable(value, 'length')) return 0;
        const length = stringObjectLength(value);
        return length > 0 ? length : 0;
    }

    // Keep the result private until its prototype is restored. Without inherited setters or read-only
    // indices, indexed writes create own data properties without a descriptor allocation per element.
    function createResultArray() {
        return setPrototypeOf([], null);
    }

    // Each built-in reads length once. Check that very read, without touching elements it may skip or
    // delaying writes that later getters can observe. A fresh target avoids proxy invariants on a non-configurable source length.
    function checkedArrayLike(source, max, checkIterator = false) {
        // Array methods use IsArray to decide whether to consult the source's Symbol.species.
        const target = !checkIterator && isArray(source) ? [] : {};
        return new ProxyConstructor(target, {
            __proto__: null,
            get(_, key) {
                if (key === 'length') {
                    const length = toLength(source.length);
                    check(length, max);
                    return length;
                }
                if (checkIterator && key === iteratorSymbol) {
                    // TypedArray.from must validate its constructor before looking up the iterator.
                    const iterate = source[key];
                    if (iterate === undefined || iterate === null) return undefined;
                    if (typeof iterate !== 'function') throw new TypeErrorConstructor('Source is not iterable');
                    return () => boundedValues(source, iterate);
                }
                return source[key];
            },
            has(_, key) { return key in source; },
            set(_, key, value) { source[key] = value; return true; },
            deleteProperty(_, key) { return delete source[key]; }
        });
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

    // V8 detects cyclic joins by receiver identity. Only recursive calls need the same view.
    const join = Array.prototype.join;
    const toLocaleString = Array.prototype.toLocaleString;
    const activeJoins = new WeakMap();
    const getJoin = Function.prototype.call.bind(WeakMap.prototype.get, activeJoins);
    const setJoin = Function.prototype.call.bind(WeakMap.prototype.set, activeJoins);
    const endJoin = Function.prototype.call.bind(WeakMap.prototype.delete, activeJoins);

    function arrayMethod(max, passesReceiver) {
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
            const joining = original === join || original === toLocaleString;
            if (joining) {
                const active = getJoin(target);
                if (active !== undefined) return apply(original, active, args);
            }
            const view = checkedArrayLike(target, max);
            if (joining) {
                setJoin(target, view);
                try {
                    return apply(original, view, args);
                } finally {
                    endJoin(target);
                }
            }
            const callback = args[0];
            if (passesReceiver && typeof callback === 'function') {
                args[0] = function (...values) {
                    values[values.length - 1] = target;
                    return apply(callback, this, values);
                };
            }
            const result = apply(original, view, args);
            return result === view ? target : result;
        };
    }

    const regularArray = arrayMethod(maxLength, false);
    const callbackArray = arrayMethod(maxLength, true);
    const callbacks = new Set(['every', 'filter', 'find', 'findIndex', 'findLast', 'findLastIndex',
        'forEach', 'map', 'reduce', 'reduceRight', 'some']);
    // Iterators are created in constant time and advance one step per call, between which the timeout applies.
    // push, pop and at do constant work per argument. toString delegates to join with the original receiver.
    const unguarded = new Set(['constructor', 'toString', 'keys', 'values', 'entries', 'push', 'pop', 'at', iteratorSymbol,
        'sort', 'toSorted', 'concat', 'flat', 'flatMap']);
    const arrayKeys = ownKeys(Array.prototype);
    for (let i = 0; i < arrayKeys.length; i++) {
        const key = arrayKeys[i];
        if (!unguarded.has(key)) wrap(Array.prototype, key, callbacks.has(key) ? callbackArray : regularArray);
    }
    const sortArray = arrayMethod(maxSortLength, false);
    wrap(Array.prototype, 'sort', sortArray);
    wrap(Array.prototype, 'toSorted', sortArray);

    function toObject(self) {
        if (self === null || self === undefined) throw new TypeErrorConstructor('Array.prototype method called on null or undefined');
        return ObjectConstructor(self);
    }

    // Appends the elements of an array, or the value itself, and returns the new count.
    function append(target, count, value, spread) {
        if (!spread) {
            check(count + 1, maxLength);
            target[count] = value;
            return count + 1;
        }
        const length = toLength(value.length);
        check(count + length, maxLength);
        for (let i = 0; i < length; i++, count++) {
            if (i in value) target[count] = value[i];
        }
        return count;
    }

    // The built-ins below read the length of each input when they reach it, after a getter of an earlier input may
    // have changed it, so they run in script, where the timeout applies between elements.
    replace(Array.prototype, 'concat', {
        concat(...items) {
            const self = toObject(this);
            const result = createResultArray();
            let count = append(result, 0, self, isSpreadable(self));
            for (let i = 0; i < items.length; i++) count = append(result, count, items[i], isSpreadable(items[i]));
            result.length = count;
            return setPrototypeOf(result, arrayPrototype);
        }
    }.concat);

    function isSpreadable(value) {
        if (value === null || (typeof value !== 'object' && typeof value !== 'function')) return false;
        const spreadable = value[spreadableSymbol];
        return spreadable !== undefined ? !!spreadable : isArray(value);
    }

    function checkedLength(source) {
        const length = toLength(source.length);
        check(length, maxLength);
        return length;
    }

    function flatten(target, count, source, depth, length = checkedLength(source)) {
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
            const length = checkedLength(source);
            const levels = depth === undefined ? 1 : floor(+depth);
            const result = createResultArray();
            result.length = flatten(result, 0, source, levels > 0 ? levels : 0, length);
            return setPrototypeOf(result, arrayPrototype);
        }
    }.flat);

    replace(Array.prototype, 'flatMap', {
        flatMap(callback, thisArg) {
            const source = toObject(this);
            const length = checkedLength(source);
            if (typeof callback !== 'function') throw new TypeErrorConstructor('flatMap callback is not a function');
            const result = createResultArray();
            let count = 0;
            for (let i = 0; i < length; i++) {
                if (!(i in source)) continue;
                const mapped = apply(callback, thisArg, [source[i], i, source]);
                count = isArray(mapped) ? flatten(result, count, mapped, 0) : append(result, count, mapped, false);
            }
            result.length = count;
            return setPrototypeOf(result, arrayPrototype);
        }
    }.flatMap);

    // Array.from constructs the result before advancing the iterator. Typed arrays drain the iterator
    // before converting its values. Let the built-in choose the order and bound each read in script.
    function* boundedValues(source, iterate) {
        let count = 0;
        for (const value of { [iteratorSymbol]: () => apply(iterate, source, []) }) {
            check(++count, maxLength);
            yield value;
        }
    }

    // Keep this private iterator independent of changes to Generator.prototype.
    const generator = getPrototypeOf(boundedValues.prototype);
    boundedValues.prototype = { __proto__: null, next: generator.next, return: generator.return };

    function from(original, self, args) {
        const source = args[0];
        if (source !== null && source !== undefined && (args[1] === undefined || typeof args[1] === 'function')) {
            args[0] = checkedArrayLike(source, maxLength, true);
        }
        return apply(original, self, args);
    }

    wrap(Array, 'from', from);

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

    const regExpPrototype = RegExp.prototype;
    const regExpSource = getOwnPropertyDescriptor(regExpPrototype, 'source').get;

    // IsRegExp falls back to the internal RegExp brand when Symbol.match is undefined.
    function isRegExp(pattern) {
        const match = pattern[matchSymbol];
        if (match !== undefined) return !!match;
        if (typeof pattern !== 'object' || pattern === regExpPrototype) return false;
        try {
            apply(regExpSource, pattern, []);
            return true;
        } catch (e) {
            return false;
        }
    }

    function stringReceiver(symbol) {
        return function (original, self, args) {
            if (typeof self === 'string') {
                check(self.length, maxLength);
            } else if (self !== null && self !== undefined) {
                // Symbol methods receive the original receiver before any string conversion. Let V8
                // perform the global-regexp checks and look up the method once, in its usual order.
                const receiver = self;
                const pattern = args[0];
                if (pattern !== null && pattern !== undefined) {
                    args[0] = {
                        __proto__: null,
                        get [matchSymbol]() { return isRegExp(pattern); },
                        get flags() { return pattern.flags; },
                        [toPrimitiveSymbol]() { return `${pattern}`; },
                        get [symbol]() {
                            const method = pattern[symbol];
                            if (typeof method !== 'function') return method;
                            return function (...values) {
                                values[0] = receiver;
                                return apply(method, pattern, values);
                            };
                        }
                    };
                }
                self = {
                    [toPrimitiveSymbol]() {
                        const text = `${receiver}`;
                        check(text.length, maxLength);
                        return text;
                    }
                };
            }
            return apply(original, self, args);
        };
    }

    function stringArgument(original, self, args) {
        if (args.length > 0) {
            args[0] = `${args[0]}`;
            check(args[0].length, maxLength);
        }
        return apply(original, self, args);
    }

    const stringKeys = ['split', 'match', 'matchAll', 'replace', 'replaceAll'];
    for (let i = 0; i < stringKeys.length; i++) {
        const key = stringKeys[i];
        wrap(String.prototype, key, stringReceiver(key === 'replaceAll' ? Symbol.replace : Symbol[key]));
    }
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

    // Buffer identity is immutable, even when the source's length or iterator changes.
    const nonBuffers = new WeakSet();
    const knownNonBuffer = Function.prototype.call.bind(WeakSet.prototype.has, nonBuffers);
    const rememberNonBuffer = Function.prototype.call.bind(WeakSet.prototype.add, nonBuffers);

    function isBuffer(value) {
        if (knownNonBuffer(value)) return false;
        for (let i = 0; i < bufferLengths.length; i++) {
            try {
                apply(bufferLengths[i], value, []);
                return true;
            } catch (e) {
            }
        }
        rememberNonBuffer(value);
        return false;
    }

    function isTypedArray(value) {
        return isView(value) && apply(typedArrayTag, value, []) !== undefined;
    }

    function isObject(value) {
        return value !== null && (typeof value === 'object' || typeof value === 'function');
    }

    function arrayLike(list) {
        if (!isPlainArray(list)) return checkedArrayLike(ObjectConstructor(list), maxLength);
        check(list.length, maxLength);
        return list;
    }

    const typedArrayConstructor = getPrototypeOf(Uint8Array);
    wrap(typedArrayConstructor, 'from', function (original, self, args) {
        const source = args[0];
        return isTypedArray(source) ? apply(original, self, args) : from(original, self, args);
    });
    wrap(typedArrayPrototype, 'set', function (original, self, args) {
        const source = args[0];
        if (typeof source === 'string' || (isObject(source) && !isTypedArray(source))) {
            // An offset conversion can change the source before set reads its length.
            args[0] = args[1] === undefined || typeof args[1] === 'number'
                ? arrayLike(source)
                : checkedArrayLike(ObjectConstructor(source), maxLength);
        }
        return apply(original, self, args);
    });

    // A construct trap lets the native constructor read newTarget.prototype exactly once.
    const typedArrayHandler = {
        __proto__: null,
        construct(target, args, newTarget) {
            const source = args[0];
            if (isObject(source) && !isTypedArray(source) && (isArray(source) || !isBuffer(source))) {
                args[0] = checkedArrayLike(source, maxLength, true);
            }
            return construct(target, args, newTarget);
        }
    };
    const globalKeys = ownKeys(globalThis);
    for (let i = 0; i < globalKeys.length; i++) {
        const name = globalKeys[i];
        const descriptor = getOwnPropertyDescriptor(globalThis, name);
        const original = descriptor.value;
        if (typeof original !== 'function' || getPrototypeOf(original) !== typedArrayConstructor) continue;
        const typed = new ProxyConstructor(original, typedArrayHandler);
        defineProperty(original.prototype, 'constructor', { value: typed });
        descriptor.value = typed;
        defineProperty(globalThis, name, descriptor);
    }

    function argumentList(index) {
        return function (original, self, args) {
            const list = args[index];
            if (isObject(list)) args[index] = arrayLike(list);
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
                const items = createResultArray();
                for (;;) {
                    const result = apply(step, this, []);
                    if (result === null || (typeof result !== 'object' && typeof result !== 'function'))
                        throw new TypeErrorConstructor('Iterator result is not an object');
                    if (result.done) break;
                    check(items.length + 1, maxLength);
                    items[items.length] = result.value;
                }
                return setPrototypeOf(items, arrayPrototype);
            }
        }.toArray);
    }
})
