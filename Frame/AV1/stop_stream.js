(() => {
  const streams = RemotePlayStore_SteamUI.remoteClientStreams.filter(s => String(s.m_gameid) === "250820");
  if (streams.length === 0) return {alreadyStopped: true};
  if (streams.length !== 1) throw new Error("Ambiguous inbound VR streams");
  const stream = streams[0];
  // Stop the unique VR stream regardless of its current link. Starting the
  // AV1 trial still requires the dedicated dongle.
  SteamClient.RemotePlay.StopRemoteClientStream(stream.m_unGroupID, stream.m_steamid, stream.m_gameid, stream.m_clientid);
  return {requested: true, action: "stop-direct-vr"};
})()

