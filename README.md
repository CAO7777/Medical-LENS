# Medical-LENS: A Context-Preserving Volumetric Probe for Immersive Pulmonary Preoperative Planning

Official open-source clinical VR toolkit for **"Immersive Pulmonary Analytics: A Context-Preserving Volumetric Probe for Preoperative Planning"** (*Nieyu Cao, Xian Wang, Wing-Cheung Law, and Lik-Hang Lee*, The Hong Kong Polytechnic University).

## Overview

**Medical-LENS** is a hybrid VR interaction framework designed to mitigate severe 3D vascular occlusion and mid-air navigation fatigue during pulmonary preoperative planning:
- **Density-Aware Polyfocal Volumetric Probe:** Real-time GPU point-based rendering (90+ FPS up to 1.5M points) with continuous tubular fisheye deformation and view-dependent occlusion erosion.
- **Anatomy-Aware Semantic Auto-Routing:** Morphological vessel-caliber discretization ($\mathcal{R}_{\mathrm{vessel}}$) and clinical spatial mapping into a lightweight Textual Scene Graph, enabling constrained LLM voice intent parsing (discrete Segment IDs) and deterministic collision-free centerline traversal.
- **Asymmetric Hybrid Control:** Voice-initiated macro-routing with continuous visual auditing and seamless manual 6-DOF override for micro-inspection and undistorted metric measurement.

## Requirements

- **Unity:** `2020.3 LTS`
- **VR Hardware & SDK:** Meta Quest 3 (tethered PCVR) with Meta Interaction SDK
- **Recommended Workstation:** NVIDIA RTX 4070 (or equivalent GPU supporting Compute Shaders), 32+ GB RAM
- **Voice & LLM Services (Optional, for Study 2 Auto-Routing):**
  - ASR: Qwen3-1.7B ASR / DashScope API (or OpenAI-compatible transcription endpoint)
  - LLM: OpenAI GPT-4o API

## Project Structure

```text
├── Assets/                  # Core C# scripts, GPU compute shaders, scenes, and prefabs
│   ├── my/script/code/      # SpatialAIAgent.cs (LLM orchestration) & probe/routing controllers
│   └── Scenes/              # Main VR evaluation scene (SampleScene.unity)
├── Packages/                # Unity package manifest
└── ProjectSettings/         # Unity project and XR configuration
