# Keep external Swarm services read-only

UnHost shows status, tasks, and logs for external services on local and remote Swarms. Operators use the tool that deployed each service to change it. Even a restart or a replica change updates the service specification and can conflict with that tool.

The API checks the application record and the live service identity before allowing changes. Importing a Swarm leaves external services under their existing ownership. Any future adoption workflow would require an explicit transfer of ownership.
