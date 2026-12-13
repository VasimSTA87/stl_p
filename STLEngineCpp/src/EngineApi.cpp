#include "EngineApi.h"

#include "EditorController.h"

#include <cstring>

namespace
{
	STLEngine::EditorController* FromHandle(StlEditorHandle handle)
	{
		return reinterpret_cast<STLEngine::EditorController*>(handle);
	}
}

StlEditorHandle StlEditor_Create()
{
	return new STLEngine::EditorController();
}

void StlEditor_Destroy(StlEditorHandle handle)
{
	delete FromHandle(handle);
}

bool StlEditor_NewScene(StlEditorHandle handle, const char* sceneName)
{
	if (handle == nullptr || sceneName == nullptr)
	{
		return false;
	}

	FromHandle(handle)->NewScene(sceneName);
	return true;
}

bool StlEditor_LoadScene(StlEditorHandle handle, const char* filePath)
{
	if (handle == nullptr || filePath == nullptr)
	{
		return false;
	}

	return FromHandle(handle)->LoadSceneFromFile(filePath);
}

bool StlEditor_SaveScene(StlEditorHandle handle, const char* filePath)
{
	if (handle == nullptr || filePath == nullptr)
	{
		return false;
	}

	return FromHandle(handle)->SaveSceneToFile(filePath);
}

int StlEditor_CreateObject(StlEditorHandle handle, const char* objectName)
{
	if (handle == nullptr || objectName == nullptr)
	{
		return 0;
	}

	return FromHandle(handle)->CreateObject(objectName);
}

bool StlEditor_RemoveObject(StlEditorHandle handle, int objectId)
{
	if (handle == nullptr)
	{
		return false;
	}

	return FromHandle(handle)->RemoveObject(objectId);
}

bool StlEditor_SetObjectProperty(
	StlEditorHandle handle,
	int objectId,
	const char* propertyName,
	const char* value)
{
	if (handle == nullptr || propertyName == nullptr || value == nullptr)
	{
		return false;
	}

	return FromHandle(handle)->SetObjectProperty(objectId, propertyName, value);
}

bool StlEditor_GetObjectProperty(
	StlEditorHandle handle,
	int objectId,
	const char* propertyName,
	char* outputBuffer,
	size_t outputBufferSize)
{
	if (handle == nullptr || propertyName == nullptr || outputBuffer == nullptr || outputBufferSize == 0)
	{
		return false;
	}

	const auto propertyValue = FromHandle(handle)->GetObjectProperty(objectId, propertyName);
	if (!propertyValue.has_value())
	{
		outputBuffer[0] = '\0';
		return false;
	}

	const auto copyLength = propertyValue->size() < (outputBufferSize - 1) ? propertyValue->size() : (outputBufferSize - 1);
	std::memcpy(outputBuffer, propertyValue->data(), copyLength);
	outputBuffer[copyLength] = '\0';
	return true;
}

int StlEditor_GetObjectCount(StlEditorHandle handle)
{
	if (handle == nullptr)
	{
		return 0;
	}

	return static_cast<int>(FromHandle(handle)->GetScene().Objects.size());
}
