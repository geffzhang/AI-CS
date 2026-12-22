package identityfixture

import (
	"net/http/httptest"
	"testing"

	"github.com/2930134478/AI-CS/backend/controller"
	"github.com/gin-gonic/gin"
)

func TestUninitializedHealthController(t *testing.T) {
	gin.SetMode(gin.TestMode)
	router := gin.New()
	health := controller.NewHealthController(nil, nil)
	router.GET("/health", health.HealthCheck)
	router.GET("/health/metrics", health.Metrics)
	for _, tc := range []struct {
		path string
		body string
	}{
		{"/health", `{"message":"健康检查器未初始化","status":"healthy"}`},
		{"/health/metrics", `{"message":"性能指标服务未初始化"}`},
	} {
		t.Run(tc.path, func(t *testing.T) {
			response := httptest.NewRecorder()
			router.ServeHTTP(response, httptest.NewRequest("GET", tc.path, nil))
			if response.Code != 200 || response.Header().Get("Content-Type") != "application/json; charset=utf-8" ||
				response.Body.String() != tc.body {
				t.Fatal("Uninitialized controller returned a different wire response")
			}
		})
	}
}
