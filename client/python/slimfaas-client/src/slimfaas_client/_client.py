"""
SlimFaasClient — main WebSocket connection.
"""

from __future__ import annotations

import asyncio
import json
import logging
import uuid
from typing import Any, Awaitable, Callable, Coroutine, Optional

import websockets
from websockets.asyncio.client import ClientConnection

from slimfaas_client._models import (
    AsyncCallback,
    AsyncRequest,
    StreamMessage,
    BinaryFrame,
    MessageType,
    PublishEvent,
    SlimFaasClientConfig,
    SyncBodyStream,
    SyncRequest,
    SyncResponse,
    SyncResponseWriter,
)

logger = logging.getLogger(__name__)

# Type des callbacks
AsyncRequestHandler = Callable[[AsyncRequest], Awaitable[int]]
StreamMessageHandler = Callable[[StreamMessage], Awaitable[int]]
PublishEventHandler = Callable[[PublishEvent], Awaitable[None]]
SyncRequestHandler = Callable[[SyncRequest], Awaitable[None]]


class SlimFaasRegistrationError(Exception):
    """Raised when SlimFaas rejects the client registration."""


class _HandshakeLogger(logging.LoggerAdapter):
    """Keeps the Authorization header out of the websockets DEBUG handshake trace."""

    def log(self, level: int, msg: Any, *args: Any, **kwargs: Any) -> None:
        if msg == "> %s: %s" and len(args) == 2 and str(args[0]).lower() == "authorization":
            args = (args[0], "[redacted]")
        super().log(level, msg, *args, **kwargs)


class SlimFaasClient:
    """
    SlimFaas WebSocket client.

    Conceptually each instance represents a "virtual replica" of a function
    or job. SlimFaas routes async requests and publish/subscribe events to it
    instead of making HTTP calls.

    Usage:

    .. code-block:: python

        config = SlimFaasClientConfig(
            function_name="my-job",
            subscribe_events=[SubscribeEventConfig(name="order-created")],
        )
        async with SlimFaasClient("ws://slimfaas:5003/ws", config) as client:
            client.on_async_request(handle_request)
            client.on_publish_event(handle_event)
            await client.run_forever()

    Callbacks registered via :meth:`on_async_request` and
    :meth:`on_publish_event` are invoked in separate asyncio tasks so they
    do not block the read loop.

    Parameters
    ----------
    url:
        SlimFaas WebSocket URL, e.g. ``ws://slimfaas:5003/ws``.
    config:
        Function/job configuration.
    reconnect_delay:
        Seconds between reconnection attempts (default: 5 s).
    ping_interval:
        Seconds between keepalive pings (default: 30 s, 0 to disable).
    max_message_size:
        Maximum incoming WebSocket envelope bytes, including base64/JSON overhead
        (default: 32 MiB). This does not change the server's HTTP body limits.
    max_queue:
        Incoming frame buffer high-water mark (default: 4), with backpressure.
    secret:
        Shared secret sent as ``Authorization: Bearer <secret>`` when connecting.
        Must match the server's ``SlimFaas__WebSocketSecret``. Surrounding whitespace
        is ignored (default: ``None``, no header is sent).
    """

    def __init__(
        self,
        url: str,
        config: SlimFaasClientConfig,
        *,
        reconnect_delay: float = 5.0,
        ping_interval: float = 30.0,
        max_message_size: int = 32 * 1024 * 1024,
        max_queue: int = 4,
        secret: Optional[str] = None,
    ) -> None:
        if type(max_message_size) is not int or max_message_size <= 0:
            raise ValueError("max_message_size must be a positive integer")
        if type(max_queue) is not int or max_queue <= 0:
            raise ValueError("max_queue must be a positive integer")
        self._url = url
        self._config = config
        self._reconnect_delay = reconnect_delay
        self._ping_interval = ping_interval
        self._max_message_size = max_message_size
        self._max_queue = max_queue
        self._secret = secret

        self._async_request_handler: Optional[AsyncRequestHandler] = None
        self._stream_message_handler: Optional[StreamMessageHandler] = None
        self._publish_event_handler: Optional[PublishEventHandler] = None
        self._sync_request_handler: Optional[SyncRequestHandler] = None

        self._connection_id: Optional[str] = None
        self._ws: Optional[ClientConnection] = None
        self._running = False
        self._stop_event = asyncio.Event()
        self._dispatch_tasks: set[asyncio.Task[None]] = set()

        # Pending sync request body streams: correlationId -> SyncBodyStream
        self._pending_sync_bodies: dict[str, SyncBodyStream] = {}

    # ------------------------------------------------------------------
    # Async context manager
    # ------------------------------------------------------------------

    async def __aenter__(self) -> "SlimFaasClient":
        self._running = True
        self._stop_event.clear()
        return self

    async def __aexit__(self, *_) -> None:
        await self.close()

    # ------------------------------------------------------------------
    # Callback registration
    # ------------------------------------------------------------------

    def on_async_request(self, handler: AsyncRequestHandler) -> None:
        """
        Register the callback invoked for each asynchronous request.

        The callback must return an integer HTTP status code (e.g. 200, 500).
        SlimFaas uses this code to manage retries.
        Returning 202 signals long-running processing: the callback is then
        responsible for sending the final result via :meth:`send_callback`.
        """
        self._async_request_handler = handler

    def on_publish_event(self, handler: PublishEventHandler) -> None:
        """Register the callback invoked for each publish/subscribe event."""
        self._publish_event_handler = handler

    def on_stream_message(self, handler: StreamMessageHandler) -> None:
        """Return a final status, or 202 then complete through send_callback."""
        self._stream_message_handler = handler

    def on_sync_request(self, handler: SyncRequestHandler) -> None:
        """
        Register the callback invoked for each synchronous streaming request.

        The handler receives a ``SyncRequest`` that contains a ``response``
        (:class:`SyncResponseWriter`) to build the response::

            async def handle_sync(req):
                await req.response.start(200, {"Content-Type": ["text/plain"]})
                await req.response.write(b"Hello")
                await req.response.complete()

            client.on_sync_request(handle_sync)
        """
        self._sync_request_handler = handler

    # ------------------------------------------------------------------
    # Main loop
    # ------------------------------------------------------------------

    async def run_forever(self) -> None:
        """
        Start the connection/reconnection loop. Returns when :meth:`close`
        is called.
        """
        self._running = True
        self._stop_event.clear()

        while self._running:
            try:
                await self._connect_and_loop()
            except SlimFaasRegistrationError as exc:
                logger.error("SlimFaas registration failed (fatal): %s", exc)
                break
            except Exception as exc:
                if not self._running:
                    break
                logger.warning(
                    "WebSocket disconnected (%s). Reconnecting in %.1f s…",
                    exc,
                    self._reconnect_delay,
                )
                await asyncio.sleep(self._reconnect_delay)

    async def close(self) -> None:
        """Shut down the client cleanly."""
        self._running = False
        self._stop_event.set()
        if self._ws is not None:
            await self._ws.close()

    # ------------------------------------------------------------------
    # Manual callback (for long-running processing — status 202)
    # ------------------------------------------------------------------

    async def send_callback(self, element_id: str, status_code: int = 200) -> None:
        """
        Manually send the result of an asynchronous request.

        Use this when the handler returned 202 to indicate long-running processing.
        """
        if self._ws is None:
            raise RuntimeError("WebSocket is not connected")
        await self._send_json({
            "type": MessageType.ASYNC_CALLBACK,
            "correlationId": element_id,
            "payload": {
                "elementId": element_id,
                "statusCode": status_code,
            },
        })

    # ------------------------------------------------------------------
    # Internal implementation
    # ------------------------------------------------------------------

    async def _connect_and_loop(self) -> None:
        logger.info("Connecting to SlimFaas WebSocket at %s …", self._url)

        # A secret read from a file often ends with a newline, which a header value cannot carry.
        secret = self._secret.strip() if self._secret else ""
        headers = {"Authorization": f"Bearer {secret}"} if secret else None
        async with websockets.connect(  # type: ignore[attr-defined]
            self._url, additional_headers=headers,
            logger=_HandshakeLogger(logging.getLogger("websockets.client"), {}),
            max_size=self._max_message_size, max_queue=self._max_queue,
        ) as ws:
            self._ws = ws
            logger.info("Connected. Registering function '%s' …", self._config.function_name)

            await self._register(ws)

            ping_task = asyncio.create_task(self._ping_loop(ws)) if self._ping_interval > 0 else None

            try:
                async for raw in ws:
                    if isinstance(raw, bytes):
                        # Could be a binary sync frame
                        if len(raw) >= BinaryFrame.HEADER_SIZE:
                            self._handle_binary_frame(ws, raw)
                        else:
                            # Try to decode as UTF-8 text
                            try:
                                await self._handle_message(ws, raw.decode("utf-8"))
                            except UnicodeDecodeError:
                                logger.warning("Received unrecognized binary data (%d bytes)", len(raw))
                    else:
                        await self._handle_message(ws, raw)
            finally:
                if ping_task is not None:
                    ping_task.cancel()
                # Close all in-progress body streams (connection lost)
                for stream in self._pending_sync_bodies.values():
                    stream._close()
                self._pending_sync_bodies.clear()
                self._ws = None

    async def _register(self, ws: ClientConnection) -> None:
        correlation_id = str(uuid.uuid4())
        payload = self._config.to_register_payload()

        await self._send_json({
            "type": MessageType.REGISTER,
            "correlationId": correlation_id,
            "payload": payload,
        }, ws=ws)

        # Wait for the registration response
        async for raw in ws:
            if isinstance(raw, bytes):
                raw = raw.decode("utf-8")
            msg = json.loads(raw)
            if msg.get("type") == MessageType.REGISTER_RESPONSE:
                resp_payload = msg.get("payload", {})
                if not resp_payload.get("success"):
                    error = resp_payload.get("error", "Unknown registration error")
                    raise SlimFaasRegistrationError(error)
                if self._config.subscribe_streams and "streams-v1" not in resp_payload.get("capabilities", []):
                    raise SlimFaasRegistrationError("This server does not support durable Streams.")
                if (any(s.delivery_mode.value != "Single" for s in self._config.subscribe_streams)
                        and "streams-broadcast-v1" not in resp_payload.get("capabilities", [])):
                    raise SlimFaasRegistrationError("This server does not support Stream broadcast.")
                self._connection_id = resp_payload.get("connectionId")
                logger.info(
                    "Registered successfully. connectionId=%s",
                    self._connection_id,
                )
                return
            # Ignore other messages during registration
            logger.debug("Ignoring message during registration: type=%s", msg.get("type"))

    async def _handle_message(self, ws: ClientConnection, raw: str) -> None:
        try:
            msg = json.loads(raw)
        except json.JSONDecodeError:
            logger.warning("Received invalid JSON: %s", raw[:200])
            return

        msg_type = msg.get("type")
        payload = msg.get("payload")

        if msg_type == MessageType.ASYNC_REQUEST:
            if payload is None:
                logger.warning("AsyncRequest without payload")
                return
            if payload.get("streamName") is not None:
                message = StreamMessage.from_payload(payload)
                self._start_dispatch(self._dispatch_stream_message(ws, message))
                return
            req = AsyncRequest.from_payload(payload)
            self._start_dispatch(self._dispatch_async_request(ws, req))

        elif msg_type == MessageType.PUBLISH_EVENT:
            if payload is None:
                logger.warning("PublishEvent without payload")
                return
            evt = PublishEvent.from_payload(payload)
            self._start_dispatch(self._dispatch_publish_event(evt))

        elif msg_type == MessageType.PONG:
            logger.debug("Pong received")

        elif msg_type == MessageType.REGISTER_RESPONSE:
            # May arrive if registration was retried
            logger.debug("Unexpected RegisterResponse received after registration")

        else:
            logger.debug("Unhandled message type: %s", msg_type)

    def _start_dispatch(self, coroutine: Coroutine[Any, Any, None]) -> None:
        # The event loop only holds weak references to tasks. Keep handlers alive
        # while they await application work, then release completed tasks.
        task = asyncio.create_task(coroutine)
        self._dispatch_tasks.add(task)
        task.add_done_callback(self._dispatch_tasks.discard)

    async def _dispatch_async_request(self, ws: ClientConnection, req: AsyncRequest) -> None:
        if self._async_request_handler is None:
            logger.warning(
                "Received AsyncRequest for %s but no handler registered. Returning 500.",
                req.element_id,
            )
            await self._send_callback(ws, req.element_id, 500)
            return

        try:
            status_code = await self._async_request_handler(req)
        except Exception as exc:
            logger.error("AsyncRequest handler raised an exception: %s", exc, exc_info=True)
            status_code = 500

        # 202 = the client will manage the callback itself
        if status_code != 202:
            await self._send_callback(ws, req.element_id, status_code)

    async def _dispatch_stream_message(self, ws: ClientConnection, message: StreamMessage) -> None:
        status = 500
        if self._stream_message_handler is None:
            logger.error("StreamMessage %s has no handler; returning 500", message.element_id)
        else:
            try:
                status = await self._stream_message_handler(message)
            except Exception:
                logger.exception("StreamMessage handler failed for %s", message.element_id)
        await self._send_callback(ws, message.element_id, status)

    async def _dispatch_publish_event(self, evt: PublishEvent) -> None:
        if self._publish_event_handler is None:
            logger.debug("Received PublishEvent '%s' but no handler registered.", evt.event_name)
            return

        try:
            await self._publish_event_handler(evt)
        except Exception as exc:
            logger.error("PublishEvent handler raised an exception: %s", exc, exc_info=True)

    async def _send_callback(self, ws: ClientConnection, element_id: str, status_code: int) -> None:
        await self._send_json({
            "type": MessageType.ASYNC_CALLBACK,
            "correlationId": element_id,
            "payload": {
                "elementId": element_id,
                "statusCode": status_code,
            },
        }, ws=ws)

    async def _ping_loop(self, ws: ClientConnection) -> None:
        while True:
            await asyncio.sleep(self._ping_interval)
            try:
                await self._send_json({
                    "type": MessageType.PING,
                    "correlationId": str(uuid.uuid4()),
                    "payload": None,
                }, ws=ws)
            except Exception:
                break

    async def _send_json(self, data: dict, *, ws: Optional[ClientConnection] = None) -> None:
        target = ws or self._ws
        if target is None:
            raise RuntimeError("WebSocket is not connected")
        await target.send(json.dumps(data))

    async def _send_binary(self, data: bytes, *, ws: Optional[ClientConnection] = None) -> None:
        target = ws or self._ws
        if target is None:
            raise RuntimeError("WebSocket is not connected")
        await target.send(data)

    # ------------------------------------------------------------------
    # Synchronous streaming — binary frames
    # ------------------------------------------------------------------

    def _handle_binary_frame(self, ws: ClientConnection, data: bytes) -> None:
        """Route an incoming binary frame for synchronous streaming."""
        msg_type, correlation_id, flags, payload_length = BinaryFrame.decode_header(data)
        payload = data[BinaryFrame.HEADER_SIZE:BinaryFrame.HEADER_SIZE + payload_length]

        if msg_type == MessageType.SYNC_REQUEST_START:
            try:
                start = json.loads(payload.decode("utf-8"))
            except Exception as exc:
                logger.warning("Failed to parse SyncRequestStart: %s", exc)
                return
            body_stream = SyncBodyStream(asyncio.Queue())
            self._pending_sync_bodies[correlation_id] = body_stream
            response_writer = SyncResponseWriter(
                correlation_id,
                send_start=self.send_sync_response_start,
                send_chunk=self.send_sync_response_chunk,
                send_end=self.send_sync_response_end,
            )
            req = SyncRequest(
                correlation_id=correlation_id,
                method=start.get("method", "GET"),
                path=start.get("path", ""),
                query=start.get("query", ""),
                headers=start.get("headers", {}),
                body=body_stream,
                response=response_writer,
            )
            self._start_dispatch(self._dispatch_sync_request(ws, req))

        elif msg_type == MessageType.SYNC_REQUEST_CHUNK:
            stream = self._pending_sync_bodies.get(correlation_id)
            if stream is not None:
                stream._feed(payload)

        elif msg_type == MessageType.SYNC_REQUEST_END:
            stream = self._pending_sync_bodies.pop(correlation_id, None)
            if stream is not None:
                stream._close()

        elif msg_type == MessageType.SYNC_CANCEL:
            stream = self._pending_sync_bodies.pop(correlation_id, None)
            if stream is not None:
                stream._close()

        else:
            logger.debug("Unhandled binary frame type: 0x%02x", msg_type)

    async def _dispatch_sync_request(self, ws: ClientConnection, req: SyncRequest) -> None:
        if self._sync_request_handler is None:
            logger.warning(
                "Received SyncRequest for %s but no handler registered. Returning 500.",
                req.correlation_id,
            )
            await req.response.start(500)
            await req.response.complete()
            return
        try:
            await self._sync_request_handler(req)
            # Auto-complete if the handler forgot to call complete()
            await req.response.complete()
        except Exception as exc:
            logger.error("SyncRequest handler raised: %s", exc, exc_info=True)
            await self._fail_sync_response(req)

    async def _fail_sync_response(self, req: SyncRequest) -> None:
        """
        Report a failed sync handler to SlimFaas.

        A response that has not started yet becomes a 500. Once the status and
        headers have been sent, the status can no longer change, so the stream is
        cancelled: SlimFaas then aborts the HTTP response instead of waiting for
        an end of stream that never comes.
        """
        response = req.response
        try:
            if not response._started:
                await response.start(500)
                await response.complete()
            elif not response._completed:
                await self.send_sync_cancel(req.correlation_id)
        except Exception as exc:
            logger.warning(
                "Failed to report the SyncRequest handler failure for %s: %s",
                req.correlation_id,
                exc,
            )

    async def send_sync_response_start(self, correlation_id: str, response: SyncResponse) -> None:
        """Send the beginning of the sync response (status + headers)."""
        payload_json = json.dumps({
            "statusCode": response.status_code,
            "headers": response.headers,
        }).encode("utf-8")
        frame = BinaryFrame.encode(MessageType.SYNC_RESPONSE_START, correlation_id, payload_json)
        await self._send_binary(frame)

    async def send_sync_response_chunk(self, correlation_id: str, chunk: bytes) -> None:
        """Send a chunk of the sync response body."""
        frame = BinaryFrame.encode(MessageType.SYNC_RESPONSE_CHUNK, correlation_id, chunk)
        await self._send_binary(frame)

    async def send_sync_response_end(self, correlation_id: str) -> None:
        """Signal end of the sync response body."""
        frame = BinaryFrame.encode(MessageType.SYNC_RESPONSE_END, correlation_id, flags=BinaryFrame.FLAG_END_OF_STREAM)
        await self._send_binary(frame)

    async def send_sync_cancel(self, correlation_id: str) -> None:
        """Cancel an in-progress sync stream."""
        frame = BinaryFrame.encode(MessageType.SYNC_CANCEL, correlation_id)
        await self._send_binary(frame)

    # ------------------------------------------------------------------
    # Properties
    # ------------------------------------------------------------------

    @property
    def connection_id(self) -> Optional[str]:
        """Connection ID assigned by SlimFaas after registration."""
        return self._connection_id

    @property
    def is_connected(self) -> bool:
        """True if the WebSocket is currently connected and registered."""
        return self._ws is not None and self._connection_id is not None
