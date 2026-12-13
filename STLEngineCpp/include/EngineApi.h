#pragma once

#include <stdbool.h>
#include <stddef.h>

#ifdef STLENGINECPP_EXPORTS
#define STL_ENGINE_API __declspec(dllexport)
#else
#define STL_ENGINE_API __declspec(dllimport)
#endif

extern "C"
{
	typedef void* StlEditorHandle;

	STL_ENGINE_API StlEditorHandle StlEditor_Create();
	STL_ENGINE_API void StlEditor_Destroy(StlEditorHandle handle);

	STL_ENGINE_API bool StlEditor_NewScene(StlEditorHandle handle, const char* sceneName);
	STL_ENGINE_API bool StlEditor_LoadScene(StlEditorHandle handle, const char* filePath);
	STL_ENGINE_API bool StlEditor_SaveScene(StlEditorHandle handle, const char* filePath);

	STL_ENGINE_API int StlEditor_CreateObject(StlEditorHandle handle, const char* objectName);
	STL_ENGINE_API bool StlEditor_RemoveObject(StlEditorHandle handle, int objectId);

	STL_ENGINE_API bool StlEditor_SetObjectProperty(
		StlEditorHandle handle,
		int objectId,
		const char* propertyName,
		const char* value);
	STL_ENGINE_API bool StlEditor_GetObjectProperty(
		StlEditorHandle handle,
		int objectId,
		const char* propertyName,
		char* outputBuffer,
		size_t outputBufferSize);

	STL_ENGINE_API int StlEditor_GetObjectCount(StlEditorHandle handle);
}
