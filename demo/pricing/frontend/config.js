// Runtime configuration. This is a plain script (not bundled), so it can be replaced without rebuilding:
// mount your own file over /usr/share/nginx/html/config.js in the container.
window.DEMO_CONFIG = {
  graphqlUrl: '/graphql',
  healthUrl: '/health/ready',
  // requestTimeoutMs: 300000,
};
