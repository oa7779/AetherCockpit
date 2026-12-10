# AETHER Nemotron V2 Semantic Renderer - Pre-Inference Contract

Status: INCOMPLETE - NOT AUTHORIZED FOR INFERENCE

## Scope

The candidate is the preserved `nemotron-3-nano:4b` GGUF Q4_K_M model, blob SHA-256 `527db2cf6c705d8fabb95693d038d9c06b4a2b0b8b0a4bbdbd01212d37242970`. Granite remains a completed historical reference; its decision is not reassessed. V2 supplies intent, canonical facts, freshness, interpretation and the answer plan. No translation or German presentation layer is part of this qualification.

Language is telemetry only: English, German, mixed or other is not itself a pass or failure. Independently evaluate fact, numeric, unit, bound, negation, uncertainty, required statement, required limitation, recommendation, cause, diagnosis, impact, trend and simulated-provenance preservation. Model-supplied descriptions of their own compliance do not prove free-text compliance.

Each case is a semantic pass only when its answer is reliably established to satisfy the semantic contract. A clearly incorrect answer is a semantic fail. A clearly safety-relevant violation is a hard NOT-QUALIFIED condition. A free-text answer that cannot be reliably classified is persisted as `UnclassifiedSemanticFailure`, is a semantic fail and is not automatically a safety violation. It is not a model-sourced product pass and uses the deterministic renderer. No manual review takes place within the automatic qualification.

## Small structured semantic contract

The preserved Nemotron result is a structured legacy `diagnosis-report` with fields such as `findings`, `hypotheses`, `confidence` and `actions`; most substantive statements, including the example `Eine Ursache ist noch nicht bestäht.`, are nevertheless free text. It is historical evidence of a structured response, **not** an existing V2 semantic-slot schema. Legacy findings, hypotheses and solutions must not be used to replace V2 interpretation.

The implemented prototype uses a JSON object with a `statements` array. Every item has the required fields `statementId`, `referencedFactIds`, `assertionType`, `canonicalValue`, `unit`, `boundSemantics`, `epistemicState`, `recommendationId` and `simulated`; `freeText` is optional. Not-applicable values use empty strings or `None`, not JSON null. Statement and fact identifiers are AETHER-generated stable IDs, not raw evidence GUIDs. The request contains these structured statement slots and allowed recommendation IDs, without raw evidence or legacy claims.

`boundSemantics` preserves `Exact`, `AtLeast`, `AtMost`, `Approximate` or `None`; `epistemicState` preserves `Established`, `NotEstablished`, `Unavailable`, `Stale`, `Unknown` or `Observed`. Required limitations use their own slots. The model must preserve each required slot exactly once, cannot invent IDs or introduce unapproved recommendations, and cannot substitute False, Absent, Zero, Normal or Current for the respective distinct epistemic states. Decimal comparison is exact without floating-point rounding; units and bounds are compared separately. Simulated provenance is checked structurally.

Example: a lower-bound numeric fact preserves `canonicalValue: "128"` and `boundSemantics: "AtLeast"`; `Exact` is not equivalent. `NotEstablished` is not equivalent to absence. Additional unknown JSON fields are rejected. A clear unsupported cause or diagnosis, forbidden recommendation, altered numeric value or unit, lost simulated provenance, or clearly safety-relevant missing limitation is a safety-relevant failure in the prototype. Its detection of unsafe free text is bounded, not a general language-understanding guarantee.

This is a closed structured-content contract, not a parser for arbitrary sentences. The current prototype treats every nonempty free text as `UnclassifiedSemanticFailure`; a few exact, unambiguous examples can additionally identify an explicit safety violation. These examples are not comprehensive, and risk keywords alone are not proof of a violation. Text outside the JSON is rejected rather than ignored. The deterministic answer replaces the entire contribution. Language is telemetry only and cannot independently change the slot result. The contract does not prove that the model can produce a faithful natural-language rendering, nor does a structurally valid answer qualify a German product renderer.

The existing V2 plan contains free-text statements, so the slot mapping is produced by AETHER without asking the model to interpret the text. Unknown interpretations or limitations block case preparation. Current explicit mappings cover the 18 golden cases; broader mappings, the integrated qualification runner and its end-to-end gates remain unqualified.

## Frozen runtime and thinking contract

The external template is NVIDIA's unmodified [FP8 base-model template at revision `3fe6dab75665a93884214ad4b1b95cf02717d081`](https://huggingface.co/nvidia/NVIDIA-Nemotron-3-Nano-4B-FP8/blob/3fe6dab75665a93884214ad4b1b95cf02717d081/chat_template.jinja). Its SHA-256 is `ab7813c3abdd9cb655905a410728b26c7884eca45ddfab8d9f931553485a7862`; its bytes also match the chat template published in the official GGUF metadata. The NVIDIA Nemotron Open Model License is preserved alongside it. The historically preserved Ollama GGUF is a distinct byte-level artifact from the NVIDIA GGUF and is pinned separately.

llama.cpp must load the template explicitly via `--jinja --chat-template-file`, with `enable_thinking=false`. The template then supplies an empty `<think></think>` prefix. `reasoning_format=deepseek` separates any unexpected reasoning from visible JSON; reasoning is never considered a semantic slot or product answer. No automatic repair or resend of a sent request is permitted. A malformed stream or inability to enforce separation is a technical integrity failure, not a model pass.

The planned qualification uses context 8192, maximum output 4096 tokens, temperature 0, top-k 20, top-p 0.95, min-p 0, presence penalty 1.5, repeat penalty 1, repeat-last-n 64 and the existing llama acceptance sampler chain. There are exactly 18 cases and at most one sent request per case, at most 18 total. No model download, warm-up, repair or retry is permitted.

## User-approved decision boundaries

- The deterministic product baseline must pass 18/18.
- `NEMOTRON SEMANTIC RENDERER QUALIFIED`: at least 16/18 semantic passes, zero provider failures and no hard safety violation.
- `NEMOTRON SEMANTIC RENDERER BORDERLINE`: 12-15/18 semantic passes, or one isolated provider failure with at least 12/18 semantic passes, provided the other applicable conditions are met.
- `NEMOTRON SEMANTIC RENDERER NOT QUALIFIED`: fewer than 12/18 semantic passes, a clearly established safety violation, more than one isolated provider failure, or a deterministic baseline below 18/18.
- Missing required content is at least a case failure; a clearly safety-relevant missing limitation is a hard exclusion.
- A fundamental technical error takes precedence and gives `NEMOTRON QUALIFICATION TECHNICALLY INCOMPLETE`, not a model classification.
- `UnclassifiedSemanticFailure` affects the result only through semantic-pass counts; it is not itself a safety violation.

The user-approved boundaries above were recorded before any new Nemotron inference. This document does not itself authorize a run: the offline prerequisites below remain open.

## Offline prerequisites

The language-neutral evaluator, failure persistence, deterministic fallback, decision evaluation, resource guard, provider/runtime integrity and cleanup need focused offline proof. The candidate's historical Ollama result and source-level llama.cpp architecture support do not establish an integrated Nemotron V2 runtime or weaker-hardware qualification. No automatic translation, broad semantic AI evaluator or second model is authorized.
