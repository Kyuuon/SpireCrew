// Smoke test peer. The game owns the local pipe and closes it on exit.
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { createConnection } from 'node:net';
import { createInterface } from 'node:readline';
import { setTimeout as sleep } from 'node:timers/promises';

const pipe = String.raw`\\.\pipe\SpireCrew.Test.v1`;
const model = {
    id: 'probe', label: 'probe', efforts: ['low'], tiers: ['default'],
    tierLabels: {}, defaultEffort: 'low'
};
const usage = { total: 38, input: 32, output: 6, cached: 0, reasoning: 0 };
const seats = Number(process.env.CREW_BOTS ?? 4);
assert.ok(Number.isInteger(seats) && seats >= 1 && seats <= 254, 'Invalid seat count');

async function connect() {
    const deadline = Date.now() + 35_000;
    while (Date.now() < deadline) {
        const socket = createConnection(pipe);
        const timeout = setTimeout(() => socket.destroy(new Error('Pipe connect timeout')), deadline - Date.now());
        try {
            await once(socket, 'connect');
            return socket;
        } catch (error) {
            socket.destroy();
            if (!['ENOENT', 'EBUSY', 'ECONNREFUSED'].includes(error.code)) throw error;
        } finally {
            clearTimeout(timeout);
        }
        await sleep(Math.min(150, deadline - Date.now()));
    }
    throw new Error('Game pipe unavailable after 35 seconds');
}

const seatSessions = new Map();
const players = new Map();
const pending = new Map();
let requests = 0, replies = 0, peak = 0;

function playerFor({ seat, session, results }) {
    assert.ok(Number.isInteger(seat) && seat >= 1 && seat <= seats, 'Invalid seat');
    assert.ok(typeof session === 'string' && session.length > 0, 'Missing session');
    if (!seatSessions.has(seat)) {
        for (const prior of seatSessions.values()) assert.notEqual(session, prior, 'Session shared by two seats');
        seatSessions.set(seat, session);
        players.set(session, { seat, turn: 0, played: [], results: [] });
    }
    assert.equal(seatSessions.get(seat), session, 'Session changed on seat ' + seat);
    const player = players.get(session);
    assert.ok(player, 'Reused closed seat ' + seat);
    // A nested choice may receive some of the preceding turn's results.
    player.results.push(...results);
    return player;
}

function cancel(id) {
    clearTimeout(pending.get(id)?.timer);
    pending.delete(id);
}

function end(session) {
    const player = players.get(session);
    if (!player) return; // A lobby seat can leave before ever playing.
    for (const [id, request] of pending) if (request.player === player) cancel(id);
    players.delete(session);
    assert.equal(player.turn, 3, 'Incomplete seat ' + player.seat);
}

function combat(id, player, { seat, options }) {
    ++requests;
    assert.ok(!pending.has(id), 'Duplicate live request ID');
    const turn = Number(/\bTurn=(\d+)\b/.exec(options)?.[1]);
    assert.equal(turn, player.turn + 1, 'Unexpected combat turn on seat ' + seat);
    assert.ok(turn <= 3, 'Extra player phase');
    const results = player.results.splice(0);
    if (turn > 1) {
        const previous = 'turn=' + player.turn;
        assert.ok(results.includes(previous + ' ended'), 'Missing turn result on seat ' + seat);
        const played = results.filter(fact => fact.startsWith(previous + ' played card='));
        assert.deepEqual(played, player.played, 'Wrong executed cards on seat ' + seat);
    }

    // Different orders make a crossed history observable even for identical characters.
    const plays = [];
    player.played = [];
    if (turn === 1 && seat % 2 === 1) {
        for (const line of options.split('\n')) {
            const card = /^(\d+) (DEFEND(?:_\w+)?)\+? cost=/.exec(line);
            if (!card || line.includes('currently-unplayable') || !/\btargets=-1(?:\s|$)/.test(line)) continue;
            plays.push([Number(card[1]), -1]);
            player.played.push('turn=1 played card=' + card[2] + ' target=-1');
            break;
        }
    }
    // Leave the reader free to receive all seats while these timers overlap.
    // A queue longer than the normal deadline, then a provider retry during
    // inference. Neither phase may cause an overlapping replacement request.
    const slow = seats === 1 && turn === 2;
    if (slow) {
        send({ id, phase: 'queued' });
        setTimeout(() => send({ id, phase: 'thinking' }), 19000);
        setTimeout(() => send({ id, phase: 'retry' }), 25000);
    }
    const timer = setTimeout(() => {
        pending.delete(id);
        player.turn = turn;
        reply(id, { plays });
        ++replies;
        if (slow) console.log('PASS 19s queue and 19s inference including provider retry without resubmission');
    }, slow ? 38000 : 720);
    pending.set(id, { timer, player });
    peak = Math.max(peak, pending.size);
    console.log('combat seat=%d turn=%d pending=%d plays=%j', seat, turn, pending.size, plays);
}

let socket = await connect();
let lost, late, recovered = false;
const send = message => socket.write(JSON.stringify(message) + '\n');
const reply = (id, action) => send({ id, action, usage, model: model.id });
try {
    for (;;) {
        const lines = createInterface({ input: socket, crlfDelay: Infinity });
        let reconnect = false;
        for await (const line of lines) {
            const { id, op, observation, session } = JSON.parse(line.trim());
            if (op === 'end') {
                end(session);
                continue;
            }
            assert.ok(id != null, 'Missing request ID');
            if (op === 'models') send({ id, models: lost ? [{...model,id:'different'},model] : [model] });
            else if (op === 'cancel') {
                if (id === late) {
                    reply(id, { plays: [] });
                    console.log('late reply after deadline');
                }
                cancel(id);
            }
            else if (op === 'play') {
                assert.equal(observation.settings.model, model.id, 'Reconnection changed the selected model');
                if (seats === 1 && observation.kind === 'combat' && !recovered) {
                    if (!lost) {
                        lost = { id, observation };
                        reconnect = true;
                        break;
                    }
                    assert.equal(observation.session, lost.observation.session);
                    assert.deepEqual(observation.results, lost.observation.results);
                    // The human ends turn while the silent request is in flight.
                    // A retry must preserve our options and refresh the ally state.
                    const expected = late ? lost.observation.options.replace(' 行动中', ' 已结束') : lost.observation.options;
                    assert.equal(observation.options.split('\n上次请求')[0], expected);
                    assert.notEqual(id, lost.id);
                    if (!late) {
                        reply(lost.id, { plays: [] });
                        late = id; // Leave the new request unanswered until cancellation.
                        continue;
                    }
                    assert.notEqual(id, late);
                    recovered = true;
                    console.log('PASS reconnected and retried the original decision after timeout');
                }
                const player = playerFor(observation);
                if (observation.kind === 'combat') combat(id, player, observation);
                else reply(id, [0]);
            } else assert.fail('Unexpected operation ' + op);
        }
        if (!reconnect) break;
        socket.destroy();
        socket = await connect();
    }
} finally {
    for (const id of pending.keys()) cancel(id);
    socket.destroy();
}

if (seats === 1) assert.ok(recovered, 'No recovery after disconnect and timeout');
for (const session of players.keys()) end(session);
assert.equal(seatSessions.size, seats, 'Missing seat sessions');
assert.equal(requests, seats * 3, 'Wrong combat request count');
assert.equal(replies, seats * 3, 'Canceled or unfinished combat request');
assert.equal(peak, seats, 'Expected all seats to think simultaneously');
console.log('PASS external sessions=%d turns=3 requests=%d replies=%d peak=%d', seats, requests, replies, peak);
