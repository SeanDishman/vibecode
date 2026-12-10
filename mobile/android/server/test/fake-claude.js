#!/usr/bin/env node
/*
 * A scripted stand-in for the Claude Code CLI, speaking the same stream-json + control protocol the real one does
 * (shapes copied from claude 2.1.322 on Linux). The server test suite points VIBECODE_CLAUDE at this file so every
 * flow - streaming, tool cards, permissions, questions, plans, task lists, interrupts, sign-in - can be exercised
 * deterministically, with no account and no network.
 *
 * Scenario is picked from the prompt text: hello | edit | danger | question | plan | todo | slow | fail.
 * State that must outlive a process (login) lives in $FAKE_CLAUDE_STATE.
 */
'use strict';
const fs = require('fs');
const path = require('path');
const readline = require('readline');

const STATE = process.env.FAKE_CLAUDE_STATE || path.join(require('os').tmpdir(), 'fake-claude-state.json');
const state = () => { try { return JSON.parse(fs.readFileSync(STATE, 'utf8')); } catch { return {}; } };
const save = s => fs.writeFileSync(STATE, JSON.stringify(s));
const out = o => process.stdout.write(JSON.stringify(o) + '\n');
const args = process.argv.slice(2);

if (args[0] === '--version') { process.stdout.write('9.9.9 (Claude Code)\n'); process.exit(0); }
if (args[0] === 'update') { process.stdout.write('Claude Code is up to date (9.9.9)\n'); process.exit(0); }
if (args[0] === 'auth' && args[1] === 'status') {
  const s = state();
  const viaKey = !!process.env.ANTHROPIC_API_KEY;
  const viaToken = !!process.env.CLAUDE_CODE_OAUTH_TOKEN;
  out({ loggedIn: !!s.loggedIn || viaKey || viaToken, authMethod: viaKey ? 'api_key' : viaToken ? 'oauth_token' : s.loggedIn ? 'claude.ai' : 'none',
    apiProvider: 'firstParty', email: s.loggedIn ? 'tester@example.com' : undefined });
  process.exit(0);
}
if (args[0] === 'auth' && args[1] === 'logout') { save({ ...state(), loggedIn: false }); process.exit(0); }
if (args[0] === 'auth' && args[1] === 'login') {
  process.stdout.write('Opening browser to sign in…\n');
  process.stdout.write('If the browser didn\'t open, visit: https://claude.com/cai/oauth/authorize?code=true&client_id=test&state=abc\n');
  process.stdout.write('Paste code here if prompted > ');
  readline.createInterface({ input: process.stdin }).once('line', code => {
    if (code.trim() === 'good-code#abc') { save({ ...state(), loggedIn: true }); process.stdout.write('\nLogin successful.\n'); process.exit(0); }
    process.stdout.write('\nOAuth error: invalid code\n'); process.exit(1);
  });
  return;
}

// ---- stream-json session ----
const argValue = name => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : null; };
const sessionId = argValue('--resume') || `fake-${process.pid}-${Date.now()}`;
let mode = argValue('--permission-mode') || 'default';
let model = argValue('--model') || 'claude-opus-5-5';
const pendingPermissions = new Map();
let seq = 0;
let turn = null;
const loggedIn = () => !!state().loggedIn || !!process.env.ANTHROPIC_API_KEY || !!process.env.CLAUDE_CODE_OAUTH_TOKEN;
if (process.env.FAKE_CLAUDE_ARGS_LOG) fs.appendFileSync(process.env.FAKE_CLAUDE_ARGS_LOG, JSON.stringify(args) + '\n');

const models = [
  { value: 'default', resolvedModel: 'claude-opus-5-5', displayName: 'Default (recommended)', description: 'Use the default model (currently Opus 5.5)', supportsEffort: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'], supportsFastMode: true },
  { value: 'opus', resolvedModel: 'claude-opus-5-5', displayName: 'Opus', description: 'Opus 5.5', supportsEffort: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'], supportsFastMode: true },
  { value: 'sonnet', resolvedModel: 'claude-sonnet-5-5', displayName: 'Sonnet', description: 'Sonnet 5.5', supportsEffort: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'] },
  // Claude Code 2.1.322 lists a verified organization's Mythos rows with a blank description.
  { value: 'claude-mythos-5-2', resolvedModel: 'claude-mythos-5-2', displayName: 'Mythos 5.2', description: '', supportsEffort: true, supportedEffortLevels: ['low', 'medium', 'high', 'xhigh', 'max'], supportsFastMode: true },
];
const sleep = ms => new Promise(r => setTimeout(r, ms));

function askPermission(toolName, input, toolUseId, suggestions) {
  const id = `perm-${++seq}`;
  out({ type: 'control_request', request_id: id, request: { subtype: 'can_use_tool', tool_name: toolName, input, tool_use_id: toolUseId, permission_suggestions: suggestions || [] } });
  return new Promise(resolve => pendingPermissions.set(id, resolve));
}

function streamText(text) {
  out({ type: 'stream_event', event: { type: 'message_start', message: { id: `m${++seq}` } }, parent_tool_use_id: null, session_id: sessionId });
  out({ type: 'stream_event', event: { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }, parent_tool_use_id: null, session_id: sessionId });
  for (const word of text.split(/(?<= )/)) out({ type: 'stream_event', event: { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: word } }, parent_tool_use_id: null, session_id: sessionId });
  out({ type: 'stream_event', event: { type: 'content_block_stop', index: 0 }, parent_tool_use_id: null, session_id: sessionId });
  out({ type: 'assistant', message: { role: 'assistant', model, content: [{ type: 'text', text }] }, parent_tool_use_id: null, session_id: sessionId });
}

function tool(name, input) {
  const id = `toolu_${++seq}`;
  out({ type: 'assistant', message: { role: 'assistant', model, content: [{ type: 'tool_use', id, name, input }] }, parent_tool_use_id: null, session_id: sessionId });
  return id;
}

function toolResult(id, content, isError) {
  out({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content, is_error: !!isError }] }, parent_tool_use_id: null, session_id: sessionId });
}

function result(isError, text, subtype) {
  // Like the real CLI, a message steered in mid-turn is answered inside the same turn, before its result.
  if (turn && turn.steer && !isError) { const s = turn.steer; turn.steer = null; streamText(`Also noted: ${s}`); }
  out({ type: 'result', subtype: subtype || 'success', is_error: !!isError, result: text || '', session_id: sessionId, total_cost_usd: 0.0123 * (++seq % 7 + 1),
    usage: { input_tokens: 1200, cache_creation_input_tokens: 0, cache_read_input_tokens: 300, output_tokens: 80 } });
}

async function runTurn(prompt, cur) {
  out({ type: 'system', subtype: 'init', cwd: process.cwd(), session_id: sessionId, model, permissionMode: mode, apiKeySource: 'none' });
  if (!loggedIn()) {
    out({ type: 'assistant', message: { role: 'assistant', model: '<synthetic>', content: [{ type: 'text', text: 'Not logged in · Please run /login' }] }, error: 'authentication_failed', parent_tool_use_id: null, session_id: sessionId });
    result(true, 'Not logged in · Please run /login');
    return;
  }
  const p = prompt.toLowerCase();
  if (p.includes('edit')) {
    const input = { file_path: path.join(process.cwd(), 'hello.txt'), old_string: 'hello\nworld', new_string: 'hello\nthere\nworld' };
    const id = tool('Edit', input);
    const decision = await askPermission('Edit', input, id, [{ type: 'addRules', rules: [{ toolName: 'Edit' }], behavior: 'allow', destination: 'session' }]);
    if (cur.interrupted) return;
    if (decision.behavior === 'allow') { toolResult(id, 'The file hello.txt has been updated.'); streamText('Edited hello.txt.'); }
    else { toolResult(id, `Permission denied: ${decision.message}`, true); streamText('Okay, I left the file alone.'); }
    result(false, 'done');
  } else if (p.includes('danger')) {
    const input = { command: 'rm -rf build/', description: 'Delete the build folder' };
    const id = tool('Bash', input);
    const decision = await askPermission('Bash', input, id);
    if (cur.interrupted) return;
    toolResult(id, decision.behavior === 'allow' ? '' : 'denied', decision.behavior !== 'allow');
    streamText(decision.behavior === 'allow' ? 'Deleted.' : 'Not deleted.');
    result(false, 'done');
  } else if (p.includes('safe')) {
    const input = { command: 'ls -la', description: 'List files' };
    const id = tool('Bash', input);
    const decision = await askPermission('Bash', input, id);
    toolResult(id, decision.behavior === 'allow' ? 'total 0' : 'denied', decision.behavior !== 'allow');
    streamText('Listed.');
    result(false, 'done');
  } else if (p.includes('question')) {
    const input = { questions: [{ question: 'Which colour?', multiSelect: false, options: [{ label: 'Red', description: 'warm' }, { label: 'Blue', description: 'cool' }] }] };
    const id = tool('AskUserQuestion', input);
    const decision = await askPermission('AskUserQuestion', input, id);
    if (cur.interrupted) return;
    const answer = decision.updatedInput?.answers?.['Which colour?'] || '(none)';
    toolResult(id, `User answered: ${answer}`);
    streamText(`You picked ${answer}.`);
    result(false, 'done');
  } else if (p.includes('plan')) {
    const input = { plan: '## Plan\n1. Read the code\n2. Fix the bug' };
    const id = tool('ExitPlanMode', input);
    const decision = await askPermission('ExitPlanMode', input, id);
    if (cur.interrupted) return;
    toolResult(id, decision.behavior === 'allow' ? 'User approved the plan' : `Rejected: ${decision.message}`, decision.behavior !== 'allow');
    streamText(decision.behavior === 'allow' ? `Plan approved, now in ${mode}.` : 'I will keep planning.');
    result(false, 'done');
  } else if (p.includes('todo')) {
    const a = tool('TaskCreate', { subject: 'Write tests', activeForm: 'Writing tests' });
    toolResult(a, 'Task #7 created successfully: Write tests');
    const b = tool('TaskCreate', { subject: 'Ship it', activeForm: 'Shipping it' });
    toolResult(b, 'Task #8 created successfully: Ship it');
    const c = tool('TaskUpdate', { taskId: '7', status: 'in_progress' });
    toolResult(c, 'Updated task #7 status');
    const d = tool('TaskUpdate', { taskId: '7', status: 'completed' });
    toolResult(d, 'Updated task #7 status');
    streamText('Tasks recorded.');
    result(false, 'done');
  } else if (p.includes('slow')) {
    out({ type: 'stream_event', event: { type: 'message_start', message: { id: `m${++seq}` } }, parent_tool_use_id: null });
    out({ type: 'stream_event', event: { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }, parent_tool_use_id: null });
    for (let i = 0; i < 40 && !cur.interrupted; i++) {
      out({ type: 'stream_event', event: { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: `tick${i} ` } }, parent_tool_use_id: null });
      await sleep(150);
    }
    if (cur.interrupted) return;
    out({ type: 'assistant', message: { role: 'assistant', content: [{ type: 'text', text: 'slow done' }] }, parent_tool_use_id: null });
    result(false, 'done');
  } else if (p.includes('fail')) {
    result(true, 'API Error: 500 overloaded');
  } else {
    out({ type: 'stream_event', event: { type: 'message_start', message: { id: `m${++seq}` } }, parent_tool_use_id: null });
    out({ type: 'stream_event', event: { type: 'content_block_start', index: 0, content_block: { type: 'thinking', thinking: '' } }, parent_tool_use_id: null });
    out({ type: 'stream_event', event: { type: 'content_block_delta', index: 0, delta: { type: 'thinking_delta', thinking: 'Considering a greeting.' } }, parent_tool_use_id: null });
    out({ type: 'stream_event', event: { type: 'content_block_stop', index: 0 }, parent_tool_use_id: null });
    out({ type: 'assistant', message: { role: 'assistant', content: [{ type: 'thinking', thinking: 'Considering a greeting.', signature: 'x' }] }, parent_tool_use_id: null });
    streamText(`Hi! You said: ${prompt}`);
    result(false, 'done');
  }
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', async line => {
  let m;
  try { m = JSON.parse(line); } catch { return; }
  if (m.type === 'control_request') {
    const r = m.request || {};
    const ok = response => out({ type: 'control_response', response: { subtype: 'success', request_id: m.request_id, response } });
    if (r.subtype === 'initialize') return ok({ commands: [{ name: 'compact', description: 'Compact the conversation', argumentHint: '[instructions]' }, { name: 'review', description: 'Review a pull request', argumentHint: '' }], models, account: { tokenSource: loggedIn() ? 'oauth' : 'none' } });
    if (r.subtype === 'set_permission_mode') { mode = r.mode; return ok({}); }
    if (r.subtype === 'set_model') { model = r.model; return ok({}); }
    if (r.subtype === 'apply_flag_settings') return ok({});
    if (r.subtype === 'interrupt') {
      if (turn) turn.interrupted = true;
      turn = null;   // the interrupted turn is over; the next message starts a fresh one
      for (const [id, resolve] of pendingPermissions) { out({ type: 'control_cancel_request', request_id: id }); resolve({ behavior: 'deny' }); }
      pendingPermissions.clear();
      ok({});
      out({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] }, parent_tool_use_id: null });
      result(true, '', 'error_during_execution');
      return;
    }
    return out({ type: 'control_response', response: { subtype: 'error', request_id: m.request_id, error: 'unsupported' } });
  }
  if (m.type === 'control_response') {
    const r = m.response || {};
    const resolve = pendingPermissions.get(r.request_id);
    if (resolve) { pendingPermissions.delete(r.request_id); resolve(r.response || {}); }
    return;
  }
  if (m.type === 'user') {
    const c = m.message?.content;
    const text = typeof c === 'string' ? c : Array.isArray(c) ? c.filter(b => b.type === 'text').map(b => b.text).join('\n') : '';
    const images = Array.isArray(c) ? c.filter(b => b.type === 'image').length : 0;
    const prompt = images ? `${text} [${images} image(s)]` : text;
    // Steering: a message during a turn is folded in; this fake just mentions it at the end.
    if (turn) { turn.steer = prompt; return; }
    const mine = turn = { steer: null, interrupted: false };
    try { await runTurn(prompt, mine); } finally { if (turn === mine) turn = null; }
  }
});
rl.on('close', () => process.exit(0));
