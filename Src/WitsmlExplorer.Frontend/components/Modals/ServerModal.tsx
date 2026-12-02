import {
  Icon,
  Label,
  Switch,
  TextField,
  Tooltip
} from "@equinor/eds-core-react";
import { QueryClient, useQueryClient } from "@tanstack/react-query";
import ModalDialog, {
  ControlButtonPosition,
  ModalWidth
} from "components/Modals/ModalDialog";
import UserCredentialsModal, {
  UserCredentialsModalProps
} from "components/Modals/UserCredentialsModal";
import { Button } from "components/StyledComponents/Button";
import { useConnectedServer } from "contexts/connectedServerContext";
import {
  DisplayModalAction,
  HideModalAction,
  UserTheme
} from "contexts/operationStateReducer";
import OperationType from "contexts/operationType";
import { refreshServersQuery } from "hooks/query/queryRefreshHelpers";
import { useOperationState } from "hooks/useOperationState";
import { Server } from "models/server";
import { msalEnabled } from "msal/MsalAuthProvider";
import React, {
  CSSProperties,
  ChangeEvent,
  Dispatch,
  SetStateAction,
  useState
} from "react";
import AuthorizationService, {
  WitsmlProtocol
} from "services/authorizationService";
import NotificationService from "services/notificationService";
import ServerService from "services/serverService";
import styled from "styled-components";
import Icons from "styles/Icons";

export interface ServerModalProps {
  server: Server;
  editDisabled: boolean;
}

const ServerModal = (props: ServerModalProps): React.ReactElement => {
  const queryClient = useQueryClient();
  const { operationState, dispatchOperation } = useOperationState();
  const { colors, theme } = operationState;
  const [server, setServer] = useState<Server>(() => ({
    ...props.server,
    url: isSoapUrl(props.server.url) ? props.server.url : "",
    etpUrl:
      props.server.etpUrl ??
      (isEtpUrl(props.server.url) ? props.server.url : undefined)
  }));
  const [connectionVerified, setConnectionVerified] = useState<boolean>(false);
  const [displayUrlError, setDisplayUrlError] = useState<boolean>(false);
  const [displayEtpUrlError, setDisplayEtpUrlError] = useState<boolean>(false);
  const [displayNameError, setDisplayServerNameError] =
    useState<boolean>(false);
  const [isLoading, setIsLoading] = useState<boolean>(false);
  const { connectedServer, setConnectedServer } = useConnectedServer();
  const protocol = AuthorizationService.witsmlProtocol;

  const isAddingNewServer = props.server.id === undefined;
  const labelStyle: CSSProperties = {
    fontSize: "1rem",
    fontWeight: 500,
    color: colors.text.staticIconsDefault,
    paddingLeft: "0.9rem"
  };
  const onSubmit = async () => {
    const abortController = new AbortController();
    const serverToSave = {
      ...server,
      url: server.url || server.etpUrl || ""
    };

    setIsLoading(true);
    try {
      if (isAddingNewServer) {
        const freshServer = await ServerService.addServer(
          serverToSave,
          abortController.signal
        );
        if (freshServer) refreshServersQuery(queryClient);
      } else {
        const freshServer = await ServerService.updateServer(
          serverToSave,
          abortController.signal
        );
        if (freshServer) {
          refreshServersQuery(queryClient);
          AuthorizationService.onServerStateChange(serverToSave);
        }
      }
    } catch (error) {
      NotificationService.Instance.alertDispatcher.dispatch({
        serverUrl: null,
        message: error.message,
        isSuccess: false
      });
    } finally {
      setIsLoading(false);
      dispatchOperation({ type: OperationType.HideModal });
    }
  };

  const showCredentialsModal = () => {
    const onVerifyConnection = () => {
      setConnectionVerified(true);
      dispatchOperation({ type: OperationType.HideModal });
    };

    const etpUrl = server.etpUrl?.trim();
    const testUrl =
      protocol === WitsmlProtocol.Etp && etpUrl
        ? etpUrl
        : server.url || server.etpUrl || "";
    const userCredentialsModalProps: UserCredentialsModalProps = {
      server: { ...server, url: testUrl },
      confirmText: "Test",
      onConnectionVerified: onVerifyConnection
    };
    dispatchOperation({
      type: OperationType.DisplayModal,
      payload: <UserCredentialsModal {...userCredentialsModalProps} />
    });
  };

  const showDeleteModal = () => {
    dispatchOperation({ type: OperationType.HideModal });
    showDeleteServerModal(
      server,
      dispatchOperation,
      connectedServer,
      setConnectedServer,
      queryClient
    );
  };

  const runServerNameValidation = () => {
    setDisplayServerNameError(server.name.length === 0);
  };

  const runUrlValidation = () => {
    const url = server.url?.trim() ?? "";
    setDisplayUrlError(
      (protocol === WitsmlProtocol.Soap || url.length > 0) && !isUrlValid(url)
    );
  };

  const runEtpUrlValidation = () => {
    const url = server.etpUrl?.trim() ?? "";
    setDisplayEtpUrlError(
      (protocol === WitsmlProtocol.Etp || url.length > 0) && !isEtpUrlValid(url)
    );
  };

  const validateForm = () => {
    const soapUrl = server.url?.trim() ?? "";
    const etpUrl = server.etpUrl?.trim() ?? "";
    const soapUrlIsValid =
      soapUrl.length > 0
        ? isUrlValid(soapUrl)
        : protocol !== WitsmlProtocol.Soap;
    const etpUrlIsValid =
      etpUrl.length > 0
        ? isEtpUrlValid(etpUrl)
        : protocol !== WitsmlProtocol.Etp;
    const hasEndpoint = soapUrl.length > 0 || etpUrl.length > 0;

    return (
      server.name.length !== 0 &&
      soapUrlIsValid &&
      etpUrlIsValid &&
      hasEndpoint &&
      !isNaN(server.depthLogDecimals)
    );
  };

  const onChangeUrl = (e: ChangeEvent<HTMLInputElement>) => {
    setConnectionVerified(false);
    const url = e.target.value;
    setServer({ ...server, url });
    if (displayUrlError) {
      setDisplayUrlError(
        (protocol === WitsmlProtocol.Soap || url.trim().length > 0) &&
          !isUrlValid(url)
      );
    }
  };

  const onChangeEtpUrl = (e: ChangeEvent<HTMLInputElement>) => {
    setConnectionVerified(false);
    const etpUrl = e.target.value;
    setServer({ ...server, etpUrl: etpUrl || undefined });
    if (displayEtpUrlError) {
      setDisplayEtpUrlError(
        (protocol === WitsmlProtocol.Etp || etpUrl.trim().length > 0) &&
          !isEtpUrlValid(etpUrl)
      );
    }
  };

  const onChangeName = (e: ChangeEvent<HTMLInputElement>) => {
    if (displayNameError) {
      runServerNameValidation();
    }
    setServer({ ...server, name: e.target.value });
  };

  return (
    <ModalDialog
      heading={`${isAddingNewServer ? "Add" : "Edit"} server`}
      content={
        <>
          <ContentWrapper>
            <Label label="Server URL" style={labelStyle} htmlFor="serverUrl" />
            <TextField
              id="serverUrl"
              defaultValue={server.url}
              variant={displayUrlError ? "error" : null}
              helperText={
                displayUrlError
                  ? "Enter a valid SOAP endpoint (http:// or https://)."
                  : "SOAP endpoint. Required for SOAP; optional for ETP or Auto when an ETP URL is provided."
              }
              onChange={onChangeUrl}
              onBlur={runUrlValidation}
              required={protocol === WitsmlProtocol.Soap}
              disabled={props.editDisabled}
            />
            <Label label="ETP URL" style={labelStyle} htmlFor="etpUrl" />
            <TextField
              id="etpUrl"
              defaultValue={server.etpUrl}
              variant={displayEtpUrlError ? "error" : null}
              helperText={
                displayEtpUrlError
                  ? "Not a valid ETP server URL. ETP URL must be a secure WebSocket (wss://)."
                  : "Secure WebSocket endpoint (wss://). Required for ETP; optional for SOAP or Auto."
              }
              onChange={onChangeEtpUrl}
              onBlur={runEtpUrlValidation}
              required={protocol === WitsmlProtocol.Etp}
              disabled={props.editDisabled}
            />
            <Label
              label="Server name"
              style={labelStyle}
              htmlFor="serverName"
            />
            <TextField
              id="serverName"
              defaultValue={server.name}
              variant={displayNameError ? "error" : null}
              helperText={
                displayNameError
                  ? "A server name must have 1-64 characters"
                  : ""
              }
              onBlur={runServerNameValidation}
              onChange={onChangeName}
              required
              disabled={props.editDisabled}
            />
            <Label
              label="Server description"
              style={labelStyle}
              htmlFor="description"
            />
            <TextField
              id="description"
              defaultValue={server.description}
              onChange={(e: ChangeEvent<HTMLInputElement>) =>
                setServer({ ...server, description: e.target.value })
              }
              disabled={props.editDisabled}
            />
            {msalEnabled && (
              <>
                <Label
                  label="Roles (space delimited)"
                  style={labelStyle}
                  htmlFor="role"
                />
                <TextField
                  id="role"
                  defaultValue={server.roles?.join(" ")}
                  onChange={(e: ChangeEvent<HTMLInputElement>) =>
                    setServer({
                      ...server,
                      roles: e.target.value
                        .split(" ")
                        .filter((role: string) => role.trim() !== "")
                    })
                  }
                  disabled={props.editDisabled}
                />
                <div style={{ display: "flex", flexDirection: "row" }}>
                  <Label
                    label="Credential Ids"
                    style={labelStyle}
                    htmlFor="creds"
                  />
                  <Tooltip title="If this (space delimited) field is set, the server will use the credentials with the given ids to authenticate. Otherwise, the server will use the Server URL to find the credentials.">
                    <Icon
                      name="infoCircle"
                      color={colors.interactive.primaryResting}
                      size={18}
                    />
                  </Tooltip>
                </div>
                <TextField
                  id="creds"
                  defaultValue={server.credentialIds?.join(" ") ?? ""}
                  onChange={(e: ChangeEvent<HTMLInputElement>) =>
                    setServer({
                      ...server,
                      credentialIds: e.target.value
                        .split(" ")
                        .filter((id: string) => id.trim() !== "")
                    })
                  }
                  disabled={props.editDisabled}
                />
              </>
            )}
            <div style={{ display: "flex", flexDirection: "row" }}>
              <Label
                label="Number of decimals in depth log index"
                style={labelStyle}
                htmlFor="depthLogDecimals"
              />
              <Tooltip title="Defines the decimal precision this WITSML server uses for depth log indices. Must match the server's actual precision to prevent index conflicts when copying or comparing data between servers.">
                <Icon
                  name="infoCircle"
                  color={colors.interactive.primaryResting}
                  size={40}
                />
              </Tooltip>
            </div>
            <TextField
              id="depthLogDecimals"
              defaultValue={server.depthLogDecimals}
              variant={isNaN(server.depthLogDecimals) ? "error" : null}
              helperText={
                isNaN(server.depthLogDecimals)
                  ? "Depth log decimals must be a valid positive integer"
                  : ""
              }
              type="number"
              onChange={(e: ChangeEvent<HTMLInputElement>) =>
                setServer({
                  ...server,
                  depthLogDecimals: parseInt(e.target.value)
                })
              }
              disabled={props.editDisabled}
            />
            <div style={{ display: "flex", flexDirection: "row" }}>
              <Label label="Priority" style={labelStyle} htmlFor="isPriority" />
              <Tooltip title="Marking a server as a priority allows you to filter and only display these servers throughout the application.">
                <Icon
                  name="infoCircle"
                  color={colors.interactive.primaryResting}
                  size={18}
                />
              </Tooltip>
            </div>
            <Switch
              id="isPriority"
              style={{ maxWidth: "fit-content" }}
              checked={server.isPriority}
              onChange={() =>
                setServer({
                  ...server,
                  isPriority: !server.isPriority
                })
              }
              size={theme === UserTheme.Compact ? "small" : "default"}
            />
            <ButtonWrapper>
              {connectionVerified && (
                <Icons
                  name="done"
                  color={colors.interactive.primaryResting}
                  size={32}
                />
              )}
              <Button
                disabled={
                  displayUrlError ||
                  displayEtpUrlError ||
                  !hasTestableEndpoint(server, protocol) ||
                  connectionVerified
                }
                onClick={showCredentialsModal}
                variant="outlined"
              >
                {"Test connection"}
              </Button>
            </ButtonWrapper>
          </ContentWrapper>
        </>
      }
      onSubmit={onSubmit}
      isLoading={isLoading}
      onDelete={server.id && !props.editDisabled ? showDeleteModal : null}
      buttonPosition={ControlButtonPosition.TOP}
      confirmDisabled={props.editDisabled || !validateForm()}
      width={ModalWidth.LARGE}
    />
  );
};

export const showDeleteServerModal = (
  server: Server,
  dispatchOperation: (action: HideModalAction | DisplayModalAction) => void,
  connectedServer: Server,
  setConnectedServer: Dispatch<SetStateAction<Server>>,
  queryClient: QueryClient
) => {
  const onCancel = () => {
    dispatchOperation({ type: OperationType.HideModal });
  };
  const onConfirm = async () => {
    const abortController = new AbortController();
    try {
      await ServerService.removeServer(server.id, abortController.signal);
      if (server.id === connectedServer?.id) {
        setConnectedServer(null);
      }
      refreshServersQuery(queryClient);
    } catch (error) {
      NotificationService.Instance.alertDispatcher.dispatch({
        serverUrl: new URL(server.url || server.etpUrl),
        message: error.message,
        isSuccess: false
      });
    } finally {
      dispatchOperation({ type: OperationType.HideModal });
    }
  };
  const confirmModal = (
    <ModalDialog
      heading={`Remove the server "${server.name}"?`}
      content={<>Removing a server will permanently remove it from the list.</>}
      confirmColor={"danger"}
      confirmText={"Remove server"}
      onCancel={onCancel}
      onSubmit={onConfirm}
      isLoading={false}
      switchButtonPlaces={true}
    />
  );
  dispatchOperation({
    type: OperationType.DisplayModal,
    payload: confirmModal
  });
};

const isUrlValid = (url: string) => {
  return isSoapUrl(url);
};

const isEtpUrlValid = (url: string) => {
  if (url === null || url === undefined || url.trim() === "") return true;
  return isEtpUrl(url);
};

const isSoapUrl = (url: string) => {
  try {
    const urlObj = new URL(url);
    return urlObj.protocol === "http:" || urlObj.protocol === "https:";
  } catch {
    return false;
  }
};

const isEtpUrl = (url: string) => {
  try {
    return new URL(url).protocol === "wss:";
  } catch {
    return false;
  }
};

const hasTestableEndpoint = (server: Server, protocol: WitsmlProtocol) => {
  if (protocol === WitsmlProtocol.Soap) return isSoapUrl(server.url);
  if (protocol === WitsmlProtocol.Etp) return isEtpUrl(server.etpUrl);
  return isSoapUrl(server.url) || isEtpUrl(server.etpUrl);
};

const ContentWrapper = styled.div`
  display: grid;
  grid-template-columns: 12em 1fr;
  align-items: center;
  margin: 0.5rem 6rem 0.75rem 2.5rem;
  row-gap: 1.5rem;
`;

const ButtonWrapper = styled.div`
  grid-column: 2/3;
  display: flex;
  align-items: center;
  justify-content: flex-end;
`;

export default ServerModal;
