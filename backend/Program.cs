using Demotrack.Canonical;

return await CanonicalHost.RunAsync(args is ["canonical", .. var canonicalArgs] ? canonicalArgs : args);
