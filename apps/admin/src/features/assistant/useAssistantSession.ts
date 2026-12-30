import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { usePermissions } from '@dcms/ui';
import { aiPrompt, type AiPromptOverrides } from '@dcms/core';
import {
  type ContentBlock,
  type Message,
  type TurnUsage,
  NoApiKeyError,
  streamAssistantTurn,
  type ToolResultBlock,
  type ToolUseBlock,
} from '../ide/agent/client';
import { type AiPageContext } from './context';
import { type Attachment, addAttachments, describeAttachments } from './attachments';
import {
  appendMessages,
  conversationsKey,
  type ConversationDetail,
  titleFrom,
} from './conversations';
import { api } from '../../lib/api';
import { type AiMode, decide, DEFAULT_MODE, rememberMode, storedMode } from '../agent/modes';
import {
  errorStep,
  PAGE_CONTEXT,
  sayStep,
  type Step,
  stepsFromMessages,
  type ToolStep,
  toolStep,
  userStep,
} from './steps';
import { canWrite, findTool, toolDefinitions, toolsFor, type AssistantTool } from './tools';
import { capResult, markUntrusted } from '../agent/runtime';
import { withCacheHints } from '../agent/modelRouter';
import {
  archive,
  compactions,
  contextStart,
  continuation,
  promptTokens,
  summarize,
  toWire,
} from '../agent/compaction';
import { can } from '@dcms/core';
import { Perm } from '../../lib/permissions';
import type { CompactionStep } from './steps';
import { useContractTools } from './contractTools';
import { DELEGATION_TOOLS } from './delegationTools';
import { knowledgeTools } from '../agent/knowledgeTools';
import { agentPolicy } from '../agent/policy';
import { ASK_USER, type AgentAnswers, describeAsk, formatAnswers, parseQuestions } from '../agent/ask';
import type { PendingQuestion } from '../agent/hostStore';

const MAX_TOKENS = 4000;

/** A call waiting on the operator, with everything the card needs to describe it honestly. */
export interface PendingApproval {
  step: ToolStep;
  tool: AssistantTool;
  /** True for publishing, scheduling and deleting — the card is coloured for it. */
  dangerous: boolean;
}

export interface SessionOptions {
  /** The conversation to continue, or null to start a fresh one on the next question. */
  conversationId: string | null;
  /** Called with the id of the conversation created for a first question. */
  onConversationChange: (id: string) => void;
}

/** The text blocks of a finished turn, joined as the operator would read them. */
function textOf(blocks: readonly ContentBlock[]): string {
  return blocks
    .filter((block) => block.type === 'text')
    .map((block) => String((block as { text?: unknown }).text ?? ''))
    .join('')
    .trim();
}

export function systemPrompt(
  page: AiPageContext | null,
  mode: AiMode,
  attachments: number,
  overrides?: AiPromptOverrides | null,
): string {
  const writes = decide(mode, 'safe') !== 'unavailable';
  return [
    aiPrompt('assistant', overrides),
    aiPrompt('knowledge', overrides),
    ...(writes ? [aiPrompt('assistant.writes', overrides)] : []),
    ...(attachments > 0 ? [aiPrompt('assistant.attachments', overrides)] : []),
    ...(page?.area === 'data-platform' ? [aiPrompt('assistant.dataPlatform', overrides)] : []),
  ].join('\n\n');
}

/**
 * Where the operator is, sent with their message rather than in the system prompt.
 *
 * <p>It changes on every navigation, and the system prompt is the front of the prompt cache's
 * prefix: a page summary there rebuilt the cache for the whole conversation every time the
 * operator moved. On their message it is appended like everything else.</p>
 */
function withPageContext(prompt: string, page: AiPageContext | null): Message['content'] {
  if (!page) return prompt;
  const selected = page.selection?.length ? ` (${page.selection.length} selected)` : '';
  return [
    { type: 'text', text: prompt },
    { type: 'text', text: `${PAGE_CONTEXT} ${page.summary}${selected}` },
  ] as ContentBlock[];
}

/**
 * The assistant's turn loop, in the browser.
 *
 * <p>Same shape as the IDE agent's — each model turn is POSTed to the admin-api proxy, which
 * injects the operator's Vault-stored key and streams the response back, so the key never
 * reaches the browser — but a different tool set, a stored transcript, and a mode that decides
 * which calls stop for a person.</p>
 *
 * <p>The tools are resolved from the caller's permissions <em>and the mode</em> on every send
 * rather than once, so a role change or a switched mode mid-conversation takes effect on the
 * next question instead of at the next reload.</p>
 */
export function useAssistantSession(page: AiPageContext | null, options: SessionOptions) {
  const { conversationId, onConversationChange } = options;
  const me = usePermissions();
  const queryClient = useQueryClient();
  const [steps, setSteps] = useState<Step[]>([]);
  const [running, setRunning] = useState(false);
  const [needsKey, setNeedsKey] = useState(false);
  // Which provider the server resolved when it refused, so the panel can name it.
  const [keyProvider, setKeyProvider] = useState<string | null>(null);
  const [mode, setModeState] = useState<AiMode>(storedMode);
  const [pending, setPending] = useState<PendingApproval | null>(null);
  const [question, setQuestion] = useState<PendingQuestion | null>(null);
  const [attachments, setAttachments] = useState<Attachment[]>([]);
  const [loading, setLoading] = useState(false);
  const [unsaved, setUnsaved] = useState(false);
  const [readOnly, setReadOnly] = useState(false);

  const abort = useRef<AbortController | null>(null);
  const history = useRef<Message[]>([]);
  /** Where `history` has been cut for the wire. Reset whenever `history` is replaced. */
  /**
   * Thinking blocks before this index of `history` are not sent: they are bound to a system prompt
   * or tool set that has since changed (a mode switch), or to a session that is not this one.
   */
  const stripBefore = useRef(0);
  /** The provider's count for the last call, and where `history` stood after its answer. */
  const lastUsage = useRef<{ usage: TurnUsage | null; at: number }>({ usage: null, at: 0 });
  /** The system prompt and tool names last sent, to notice a mode switch changing them. */
  const requestShape = useRef<string | null>(null);
  const decideCall = useRef<((ok: boolean) => void) | null>(null);
  const answerCall = useRef<((answers: AgentAnswers) => void) | null>(null);
  // Tools the operator has waved through for the rest of this conversation. Per conversation,
  // never per browser: "yes, publish, stop asking" is about this piece of work.
  const standing = useRef<Set<string>>(new Set());
  const conversation = useRef<string | null>(conversationId);
  const loaded = useRef<string | null>(null);
  /**
   * The workspace provider this conversation runs on; null is the default. Picked before the
   * first question and kept for the conversation (the ref is what the running loop reads).
   */
  const [providerId, setProviderState] = useState<string | null>(null);
  const provider = useRef<string | null>(null);
  const setProviderId = useCallback((id: string | null) => {
    if (conversation.current) return;
    provider.current = id;
    setProviderState(id);
  }, []);

  const pluginTools = useContractTools();
  // Plugin contract tools, and the hand-off to site agents — which is the assistant's alone.
  // The knowledge store too, over every scope: the assistant serves the whole workspace.
  const contractTools = useMemo(() => [...pluginTools, ...DELEGATION_TOOLS, ...knowledgeTools(null)], [pluginTools]);
  const writable = canWrite(me, contractTools);
  // A role that lost content:write between page loads must not keep a remembered write mode.
  const effectiveMode: AiMode = writable ? mode : 'read';
  const available = toolsFor(me, effectiveMode, contractTools);

  /** `ask_user`: the run waits on the card until the operator answers, skips or stops it. */
  const askTool = useMemo<AssistantTool>(
    () => ({
      ...ASK_USER,
      describe: describeAsk,
      run: async (input) => {
        const questions = parseQuestions(input);
        if (typeof questions === 'string') throw new Error(questions);
        const answers = await new Promise<AgentAnswers>((resolve) => {
          answerCall.current = resolve;
          setQuestion({ id: crypto.randomUUID(), questions });
        });
        return formatAnswers(questions, answers);
      },
    }),
    [],
  );

  /** Answer the questions card, or skip it with `null`. */
  const answer = useCallback((answers: AgentAnswers) => {
    setQuestion(null);
    answerCall.current?.(answers);
    answerCall.current = null;
  }, []);

  const push = (step: Step) => setSteps((current) => [...current, step]);

  const patchStep = useCallback((id: string, changes: Partial<ToolStep>) => {
    setSteps((current) =>
      current.map((step) =>
        step.id === id && step.kind === 'tool' ? { ...step, ...changes } : step,
      ),
    );
  }, []);

  /**
   * Rewrite the answer bubble a turn is streaming into.
   *
   * <p>Separate from {@link patchStep} because that one narrows to tool cards. Passing empty
   * text removes the bubble: a turn whose text blocks were all whitespace must not leave an
   * empty box behind the tool cards it actually produced.</p>
   */
  const patchSay = useCallback((id: string, text: string) => {
    setSteps((current) =>
      text
        ? current.map((step) =>
            step.id === id && step.kind === 'assistant' ? { ...step, text } : step,
          )
        : current.filter((step) => step.id !== id),
    );
  }, []);

  const setMode = useCallback((next: AiMode) => {
    setModeState(next);
    rememberMode(next);
    // Stored on the conversation too, so resuming it resumes the posture it was run in —
    // except Full auto, which the server refuses to remember on purpose.
    if (conversation.current) {
      void api
        .patch(`/admin/ai/conversations/${conversation.current}`, { mode: next })
        .catch(() => undefined);
    }
  }, []);

  /** Answer the approval card. Resolving with false is a refusal the model is told about. */
  const approve = useCallback(
    (ok: boolean, alwaysAllow = false) => {
      if (ok && alwaysAllow && pending) standing.current.add(pending.tool.name);
      setPending(null);
      decideCall.current?.(ok);
      decideCall.current = null;
    },
    [pending],
  );

  const requestApproval = useCallback((tool: AssistantTool, step: ToolStep) => {
    return new Promise<boolean>((resolve) => {
      decideCall.current = resolve;
      setPending({ step, tool, dangerous: tool.risk === 'dangerous' });
    });
  }, []);

  const stop = useCallback(() => {
    abort.current?.abort();
    abort.current = null;
    // An abandoned promise would hold the loop open forever behind a card nobody can see.
    decideCall.current?.(false);
    decideCall.current = null;
    setPending(null);
    answerCall.current?.(null);
    answerCall.current = null;
    setQuestion(null);
    setRunning(false);
  }, []);

  /** Start a new, empty conversation. The old one is stored and stays in the rail. */
  const reset = useCallback(() => {
    stop();
    history.current = [];
    stripBefore.current = 0;
    lastUsage.current = { usage: null, at: 0 };
    requestShape.current = null;
    standing.current = new Set();
    conversation.current = null;
    loaded.current = null;
    setSteps([]);
    setAttachments([]);
    setNeedsKey(false);
    setUnsaved(false);
    setReadOnly(false);
  }, [stop]);

  /*
   * Continue a stored conversation.
   *
   * The stored blocks are what the model produced, so they are handed straight back to it as
   * history and projected into cards for the transcript — one array, two readers, nothing to
   * keep in step.
   */
  useEffect(() => {
    if (conversationId === loaded.current) return;
    if (!conversationId) {
      if (conversation.current !== null) reset();
      return;
    }

    let cancelled = false;
    setLoading(true);
    void queryClient
      // Through the cache, under the key `useConversation` uses: the full page reads the same
      // conversation for its title and sharing state, and two requests for one resource every
      // time somebody opens a chat is a round trip nobody asked for.
      .fetchQuery({
        queryKey: [conversationsKey, 'detail', conversationId],
        staleTime: Infinity,
        queryFn: () => api.get<ConversationDetail>(`/admin/ai/conversations/${conversationId}`),
      })
      .then((detail) => {
        if (cancelled) return;
        const messages: Message[] = detail.messages.map((m) => ({
          role: m.role,
          content: m.content,
          ...(m.kind === 'compaction' ? { kind: 'compaction' as const } : {}),
        }));
        history.current = messages;
        // A stored conversation's thinking was bound to whatever was sent then; strip it, since
        // nothing guarantees this session sends the same prefix.
        stripBefore.current = messages.length;
        lastUsage.current = { usage: null, at: messages.length };
        requestShape.current = null;
        conversation.current = detail.id;
        loaded.current = detail.id;
        provider.current = detail.providerId ?? null;
        setProviderState(provider.current);
        standing.current = new Set();
        setSteps(stepsFromMessages(messages, [...available, askTool]));
        setAttachments([]);
        // Someone else's conversation is readable, never continuable: the tools would run with
        // the reader's permissions against work they did not do, and the server refuses the
        // append anyway. Saying so up front beats letting them type into a dead box.
        setReadOnly(!detail.mine);
        if (
          detail.mine &&
          (detail.mode === 'read' || detail.mode === 'careful' || detail.mode === 'agent')
        ) {
          setModeState(detail.mode);
        }
      })
      .catch(() => {
        if (!cancelled) push(errorStep('That conversation could not be opened.'));
      })
      .finally(() => !cancelled && setLoading(false));

    return () => {
      cancelled = true;
    };
    // `available` is derived from permissions and mode; re-projecting the transcript because a
    // mode changed would be busywork, so it is deliberately not a dependency.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, queryClient, reset]);

  /** Store the turns produced since the last save. Never blocks the loop. */
  const persist = useCallback(
    async (turns: readonly Message[], title?: string) => {
      const id = conversation.current;
      if (!id || turns.length === 0) return;
      try {
        await appendMessages(id, turns, title ? { title } : undefined);
        setUnsaved(false);
        void queryClient.invalidateQueries({ queryKey: [conversationsKey] });
      } catch {
        // A history that failed to save is worth saying so — quietly, in the composer — but it
        // is never worth interrupting an answer the operator is in the middle of reading.
        setUnsaved(true);
      }
    },
    [queryClient],
  );

  const send = useCallback(
    (text: string) => {
      const question = text.trim();
      if ((!question && attachments.length === 0) || running || readOnly) return;

      const files = attachments.map((a) => a.name);
      const prompt = question + describeAttachments(attachments);
      // Asking is offered in every mode: it changes nothing.
      const tools = [...toolsFor(me, effectiveMode, contractTools), askTool];
      // One id per question: the tool calls it sets off share it, so a server that records
      // them (a Dynamic Apps revision) can tell which turn of the conversation made a change.
      const runId = crypto.randomUUID();

      push(userStep(question, files));
      // Appended once any compaction is done, so the question is what follows the summary.
      const opening: Message = { role: 'user', content: withPageContext(prompt, page) };
      const firstQuestion = history.current.length === 0;

      const controller = new AbortController();
      abort.current = controller;
      setRunning(true);
      setNeedsKey(false);

      void (async () => {
        try {
          if (!conversation.current) {
            const created = await api.post<{ id: string }>('/admin/ai/conversations', {
              title: titleFrom(question || files[0] || 'New conversation'),
              mode: effectiveMode,
              pageArea: page?.area ?? null,
              providerId: provider.current,
            });
            conversation.current = created.id;
            loaded.current = created.id;
            onConversationChange(created.id);
          }
          // The prompts and limits this tenant's agents use (platform console); the shipped ones
          // if unreadable.
          const policy = await agentPolicy(queryClient);
          const system = systemPrompt(page, effectiveMode, attachments.length, policy.prompts);
          const definitions = toolDefinitions(tools);
          // A thinking block is bound to the system prompt and tools it was produced under.
          // When a mode switch changes either, the ones already in the history are stripped
          // rather than replayed into a request the provider would refuse.
          const shape = JSON.stringify([system, definitions.map((d) => d.name)]);
          if (requestShape.current !== null && requestShape.current !== shape) {
            stripBefore.current = history.current.length;
          }
          requestShape.current = shape;

          /** What is sent: the history from its last compaction, thinking stripped where bound elsewhere. */
          const wire = (): Message[] => {
            const start = contextStart(history.current);
            return history.current
              .slice(start)
              .map((message, offset) => {
                const sent = toWire(message);
                if (start + offset >= stripBefore.current || !Array.isArray(sent.content)) return sent;
                return {
                  ...sent,
                  content: (sent.content as ContentBlock[]).filter(
                    (b) => b.type !== 'thinking' && b.type !== 'redacted_thinking',
                  ),
                } as Message;
              })
              .filter((m) => !Array.isArray(m.content) || m.content.length > 0);
          };

          /**
           * Compact when the next prompt would reach the tenant's threshold (ADR 0034): the whole
           * conversation becomes one summary, archived to the knowledge store when the member may
           * write it, and the conversation continues from there.
           */
          const compactIfNeeded = async () => {
            const context = wire();
            if (context.length === 0) return;
            const tokens = promptTokens({
              lastUsage: lastUsage.current.usage,
              appended: history.current.slice(lastUsage.current.at),
              context,
              system,
              tools: definitions,
            });
            if (tokens < policy.compactAtTokens) return;

            const step: CompactionStep = { kind: 'compaction', id: crypto.randomUUID(), summary: '', archivedAt: null, saved: [], pending: true };
            push(step);
            const result = await summarize({
              system,
              tools: definitions,
              context,
              overrides: policy.prompts,
              transport: (body, handlers, signal) => streamAssistantTurn(body, handlers, signal, provider.current),
              signal: controller.signal,
            });
            const saved = await archive({
              siteId: null,
              conversationId: conversation.current,
              title: titleFrom(question || files[0] || 'Conversation'),
              part: compactions(history.current) + 1,
              fromSeq: null,
              toSeq: null,
              summary: result.summary,
              knowledge: result.knowledge,
              mayWrite: can(me, Perm.AiKnowledge),
            });
            const message = continuation({ summary: result.summary, ...saved });
            history.current.push(message);
            lastUsage.current = { usage: null, at: history.current.length };
            await persist([message]);
            setSteps((current) =>
              current.map((s) => (s.id === step.id ? { ...step, summary: result.summary, ...saved, pending: false } : s)),
            );
          };

          await compactIfNeeded();
          history.current.push(opening);
          // Turns produced this send are stored each round, so a long agentic run is kept as it
          // goes rather than only if it reaches the end.
          await persist([opening], firstQuestion ? titleFrom(question || files[0] || '') : undefined);

          for (let round = 0; round < policy.assistantMaxTurns; round++) {
            if (round > 0) await compactIfNeeded();
            let streamed = '';
            /*
             * The bubble this turn is writing into, created on its first delta.
             *
             * <p>The answer used to appear only once the whole turn had returned, which on a
             * long reply is several seconds of a spinner and then a wall of text. The deltas
             * were already arriving — they were being concatenated into a string nobody could
             * see. Rendering them as they land is the difference between waiting for an answer
             * and watching one being written, and it costs one more setState per token.</p>
             */
            let sayId: string | null = null;
            const turn = await streamAssistantTurn(
              withCacheHints({
                max_tokens: MAX_TOKENS,
                system,
                messages: wire(),
                tools: definitions,
              }),
              {
                onText: (delta) => {
                  streamed += delta;
                  if (sayId === null) {
                    // Deferred to the first delta rather than created up front: a turn that
                    // only calls tools says nothing, and an empty bubble above its cards reads
                    // as an answer that failed.
                    const step = sayStep(streamed);
                    sayId = step.id;
                    push(step);
                  } else {
                    patchSay(sayId, streamed);
                  }
                },
                onRetry: () => {
                  // Said again from the start: an empty text removes the half-written bubble.
                  if (sayId !== null) patchSay(sayId, '');
                  sayId = null;
                  streamed = '';
                },
              },
              controller.signal,
              provider.current,
            );

            const assistantTurn: Message = { role: 'assistant', content: turn.content };
            history.current.push(assistantTurn);
            lastUsage.current = { usage: turn.usage, at: history.current.length };
            /*
             * The streamed deltas when there were any, the finished blocks when there were not.
             * Not belt and braces: a turn can arrive complete without ever firing onText — a
             * provider the gateway had to translate, a cached reply — and keying the transcript
             * on the deltas alone showed the operator an empty answer for a turn the model had
             * very much answered.
             */
            const spoken = streamed.trim() || textOf(turn.content);
            // Settle the bubble on the trimmed text, or drop it if the turn said nothing after
            // all. A turn that never streamed gets its bubble now, complete.
            if (sayId !== null) patchSay(sayId, spoken);
            else if (spoken) push(sayStep(spoken));

            const calls = turn.content.filter((b): b is ToolUseBlock => b.type === 'tool_use');
            if (calls.length === 0) {
              await persist([assistantTurn]);
              break;
            }

            const results: ToolResultBlock[] = [];
            for (const call of calls) {
              const tool = findTool(tools, call.name);
              if (!tool) {
                // The model asked for something it was not offered. Tell it so rather than
                // failing the turn — it recovers by answering without the tool.
                results.push({
                  type: 'tool_result',
                  tool_use_id: call.id,
                  content: `No tool named ${call.name} is available to this user.`,
                  is_error: true,
                });
                continue;
              }

              const verdict = decide(effectiveMode, tool.risk ?? 'read');
              const needsApproval = verdict === 'approve' && !standing.current.has(tool.name);
              const card = toolStep(call, tool, needsApproval ? 'awaiting' : 'running');
              push(card);

              if (needsApproval) {
                const allowed = await requestApproval(tool, card);
                if (controller.signal.aborted) return;
                if (!allowed) {
                  patchStep(card.id, { status: 'declined', endedAt: Date.now() });
                  results.push({
                    type: 'tool_result',
                    tool_use_id: call.id,
                    content:
                      'The operator declined this change. Do not retry it; ask what to do differently.',
                    is_error: true,
                  });
                  continue;
                }
                patchStep(card.id, { status: 'running' });
              }

              try {
                const raw = await tool.run(card.input, {
                  attachments,
                  onUploaded: (name, assetId) =>
                    setAttachments((current) =>
                      current.map((a) => (a.name === name ? { ...a, assetId } : a)),
                    ),
                  trace: { conversationId: conversation.current ?? undefined, runId, toolCallId: call.id },
                });
                // Clipped with a note saying so, as the IDE runtime does: an unbounded result
                // (a whole configuration, a page of records) would crowd out the conversation.
                const content = capResult(raw, tool.maxResultChars).content;
                for (const key of tool.invalidates ?? []) {
                  void queryClient.invalidateQueries({ queryKey: [key] });
                }
                patchStep(card.id, { status: 'ok', result: content, endedAt: Date.now() });
                // Output carrying text from people with no access (form submissions, visitor
                // profiles) is fenced for the model, as the IDE runtime does.
                results.push({
                  type: 'tool_result',
                  tool_use_id: call.id,
                  content: markUntrusted(content, tool.untrustedSource),
                });
              } catch (error) {
                const message = error instanceof Error ? error.message : 'The call failed.';
                patchStep(card.id, { status: 'error', error: message, endedAt: Date.now() });
                results.push({
                  type: 'tool_result',
                  tool_use_id: call.id,
                  content: message,
                  is_error: true,
                });
              }
            }

            const resultTurn: Message = { role: 'user', content: results };
            history.current.push(resultTurn);
            await persist([assistantTurn, resultTurn]);
          }
        } catch (error) {
          if (controller.signal.aborted) return;
          if (error instanceof NoApiKeyError) {
            setNeedsKey(true);
            setKeyProvider(error.provider);
          } else {
            push(errorStep(error instanceof Error ? error.message : 'Something went wrong.'));
          }
        } finally {
          if (abort.current === controller) abort.current = null;
          setRunning(false);
        }
      })();
    },
    [
      attachments,
      effectiveMode,
      me,
      onConversationChange,
      contractTools,
      askTool,
      page,
      patchSay,
      patchStep,
      persist,
      queryClient,
      readOnly,
      requestApproval,
      running,
    ],
  );

  const attach = useCallback((files: readonly File[]) => {
    setAttachments((current) => addAttachments(current, files));
  }, []);

  const detach = useCallback((name: string) => {
    setAttachments((current) => current.filter((a) => a.name !== name));
  }, []);

  return {
    steps,
    running,
    loading,
    /** True for a conversation belonging to somebody else: readable, not continuable. */
    readOnly,
    needsKey,
    keyProvider,
    unsaved,
    mode: effectiveMode,
    setMode,
    /** False when no writing tool is reachable for this role — the mode switch is not shown. */
    writable,
    pending,
    approve,
    /** Questions the assistant asked (`ask_user`), waiting for an answer. */
    question,
    answer,
    attachments,
    attach,
    detach,
    send,
    stop,
    reset,
    conversationId: conversation.current,
    /** The provider the conversation runs on (null: the default), and picking it before it starts. */
    providerId,
    setProviderId,
    toolCount: available.length,
    /** Tools waved through for the rest of this conversation, for the composer's note. */
    standing: standing.current,
  };
}

export const DEFAULT_ASSISTANT_MODE = DEFAULT_MODE;
