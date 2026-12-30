# Qodalis.Server.Plugin.Ai

The core of the AI assistant for [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet): the contract of a model provider
(`IQdAiProvider`) that the provider plugins (`ai-anthropic`, `ai-openai`, `ai-ollama`) join through the plugin service `ai`, the conversation stores
(memory, or a database of the databases plugin), the settings, and the turn: the assistant calls the server's tools as the person it talks to, asks
before a change, and stops at once when told to. The HTTP API and the Console page come with later parts.
